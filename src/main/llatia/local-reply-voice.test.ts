import { describe, it, expect, vi } from "vitest";
import { LocalReplyVoice } from "./local-reply-voice";
const wave = Buffer.alloc(48);
wave.write("RIFF");
wave.writeUInt32LE(40, 4);
wave.write("WAVEfmt ", 8);
wave.writeUInt32LE(16, 16);
wave.writeUInt16LE(1, 20);
wave.writeUInt16LE(1, 22);
wave.writeUInt32LE(16000, 24);
wave.writeUInt32LE(32000, 28);
wave.writeUInt16LE(2, 32);
wave.writeUInt16LE(16, 34);
wave.write("data", 36);
wave.writeUInt32LE(4, 40);
const clip = { audio: wave, format: "wav" as const };
const tick = () => new Promise<void>((resolve) => setImmediate(resolve));

describe("本地 AI 逐句语音", () => {
  it("长句用首个自然停顿提前合成，标点尾巴不单独朗读", async () => {
    const synth = vi.fn().mockResolvedValue(clip), text = vi.fn();
    const voice = new LocalReplyVoice("realtime", synth, text, vi.fn(), new AbortController().signal);
    const lead = "我们先把今天刚刚挑好的蓝色拼豆摆上去，";
    voice.append(lead);
    await tick();
    expect(synth).toHaveBeenCalledWith(lead, expect.any(AbortSignal));
    voice.append("再选下一颗吧！！");
    await voice.finish();
    expect(synth).toHaveBeenCalledTimes(2);
    expect(text.mock.calls.map(c => c[0]).join("")).toBe(lead + "再选下一颗吧！！");
    voice.dispose();
  });
  it("实时首句在推理结束前与音频一起返回，后续合成串行且不等待播放", async () => {
    let release!: (value: typeof clip) => void;
    const synth = vi
      .fn()
      .mockImplementationOnce(
        () =>
          new Promise((resolve) => {
            release = resolve;
          }),
      )
      .mockResolvedValue(clip);
    const text = vi.fn(),
      audio = vi.fn();
    const voice = new LocalReplyVoice(
      "realtime",
      synth,
      text,
      audio,
      new AbortController().signal,
    );
    voice.append("第一句。第二句！末尾");
    await tick();
    expect(synth).toHaveBeenCalledTimes(1);
    expect(text).not.toHaveBeenCalled();
    release(clip);
    await tick();
    expect(text.mock.calls.map((c) => c[0])).toEqual(["第一句。", "第二句！"]);
    expect(audio.mock.calls.map((c) => c[0].segment)).toEqual([0, 1]);
    await voice.finish();
    expect(synth).toHaveBeenLastCalledWith("末尾", expect.any(AbortSignal));
    const complete = Buffer.from(voice.take()!.audioBase64, "base64");
    expect(complete.readUInt32LE(40)).toBe(12);
    expect(complete.length).toBe(56);
    voice.dispose();
  });
  it("延迟模式立即返回文本，关闭模式不生成语音", async () => {
    for (const mode of ["delayed", "off"] as const) {
      const synth = vi.fn().mockResolvedValue(clip),
        text = vi.fn(),
        audio = vi.fn();
      const voice = new LocalReplyVoice(
        mode,
        synth,
        text,
        audio,
        new AbortController().signal,
      );
      voice.append("马上显示。");
      expect(text).toHaveBeenCalledWith("马上显示。");
      await voice.finish();
      expect(synth).toHaveBeenCalledTimes(mode === "off" ? 0 : 1);
      voice.dispose();
    }
  });
  it("分帧思考标签、代码块不进入语音，长句有界", async () => {
    const synth = vi.fn().mockResolvedValue(clip);
    const voice = new LocalReplyVoice(
      "realtime",
      synth,
      vi.fn(),
      vi.fn(),
      new AbortController().signal,
    );
    for (const p of [
      "<thi",
      "nk>私密思考。",
      "</th",
      "ink>正文。\n```js\nsecret();\n```\n",
      "长".repeat(400),
      "\n```ts\nsecret();",
    ])
      voice.append(p);
    await voice.finish();
    const words = synth.mock.calls.map((c) => c[0]);
    expect(words.join("")).not.toMatch(/私密|思考|secret|think/);
    expect(words.join("")).toContain("正文。");
    expect(words.every((w) => Array.from(w).length <= 160)).toBe(true);
    voice.dispose();
  });
  it("语音失败或预算耗尽仍完整返回文字，且不把整轮标成失败", async () => {
    const text = vi.fn();
    const synth = vi.fn().mockRejectedValue(Error("offline"));
    const voice = new LocalReplyVoice(
      "realtime",
      synth,
      text,
      vi.fn(),
      new AbortController().signal,
    );
    const reply = "句子。".repeat(650);
    voice.append(reply);
    await voice.finish();
    expect(text.mock.calls.map((c) => c[0]).join("")).toBe(reply);
    expect(
      synth.mock.calls.reduce((n, c) => n + Array.from(c[0]).length, 0),
    ).toBeLessThanOrEqual(2000);
    voice.dispose();
  });
  it("取消传入正在执行的合成，丢弃过期候选和音频，后续句不再启动", async () => {
    const controller = new AbortController();
    let release!: (value: typeof clip) => void;
    const synth = vi.fn(
      () =>
        new Promise<typeof clip>((resolve) => {
          release = resolve;
        }),
    );
    const text = vi.fn(),
      audio = vi.fn();
    const voice = new LocalReplyVoice(
      "realtime",
      synth,
      text,
      audio,
      controller.signal,
    );
    voice.append("旧候选。下一句。");
    await tick();
    voice.discard();
    controller.abort();
    release(clip);
    await voice.finish();
    expect(synth.mock.calls[0][1].aborted).toBe(true);
    expect(synth).toHaveBeenCalledTimes(1);
    expect(text).not.toHaveBeenCalled();
    expect(audio).not.toHaveBeenCalled();
    voice.dispose();
  });
});
