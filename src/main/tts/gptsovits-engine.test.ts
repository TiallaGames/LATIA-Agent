import { describe, it, expect, vi } from "vitest";
import { synthesize } from "./gptsovits-engine";

describe("gptsovits-engine synthesize 输入校验", () => {
  it("日语参考和中日台词分别标明语种，短句保留完整语调", async () => {
    const wav = Buffer.alloc(48);
    wav.write("RIFF"); wav.writeUInt32LE(40, 4); wav.write("WAVEfmt ", 8); wav.writeUInt32LE(16, 16);
    wav.writeUInt16LE(1, 20); wav.writeUInt16LE(1, 22); wav.writeUInt32LE(16000, 24); wav.writeUInt32LE(32000, 28);
    wav.writeUInt16LE(2, 32); wav.writeUInt16LE(16, 34); wav.write("data", 36); wav.writeUInt32LE(4, 40);
    const fetchMock = vi.fn(async (_url: string, _options: RequestInit) => new Response(wav));
    vi.stubGlobal("fetch", fetchMock);
    try {
      for (const text of ["你好，今天好吗？", "こんにちは、元気ですか？"]) {
        await synthesize({baseUrl:"http://127.0.0.1:9887", refAudioPath:"fixture.wav", promptText:"初めまして。", text});
      }
      const requests = fetchMock.mock.calls.map(([, options]) => JSON.parse(String(options.body)));
      expect(requests[0]).toMatchObject({text_lang:"all_zh", prompt_lang:"ja", text_split_method:"cut0"});
      expect(requests[1]).toMatchObject({text_lang:"all_ja", prompt_lang:"ja", text_split_method:"cut0"});
    } finally { vi.unstubAllGlobals(); }
  });
  it("缺 baseUrl 时抛错", async () => {
    await expect(synthesize({
      baseUrl: "",
      refAudioPath: "C:/x.wav",
      promptText: "hi",
      text: "hello",
    })).rejects.toThrow(/API 地址/);
  });

  it("缺 refAudioPath 时抛错", async () => {
    await expect(synthesize({
      baseUrl: "http://localhost:9880",
      refAudioPath: "",
      promptText: "hi",
      text: "hello",
    })).rejects.toThrow(/参考音频/);
  });

  it("缺 promptText 时抛错", async () => {
    await expect(synthesize({
      baseUrl: "http://localhost:9880",
      refAudioPath: "C:/nonexistent.wav",
      promptText: "",
      text: "hello",
    })).rejects.toThrow(/参考音频.*文本|参考文本/);
  });

  it("缺 text 时抛错", async () => {
    await expect(synthesize({
      baseUrl: "http://localhost:9880",
      refAudioPath: "C:/nonexistent.wav",
      promptText: "hi",
      text: "",
    })).rejects.toThrow(/合成文本|text/);
  });

  it("参考音频不在本机时仍把路径交给云端语音服务", async () => {
    const fetchMock = vi.fn(async () => new Response(Buffer.from("RIFF"), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);
    const result = await synthesize({
      baseUrl: "http://127.0.0.1:9887",
      refAudioPath: "C:/missing/28_QuietClarity.wav",
      promptText: "hi",
      text: "hello",
    });
    expect(result.audio.length).toBeGreaterThan(0);
    expect(fetchMock).toHaveBeenCalledOnce();
    vi.unstubAllGlobals();
  });
});

it("取消会中止响应正文读取，而不是收到响应头后失去超时保护", async () => {
  const cancelled = new AbortController();
  let bodySignal: AbortSignal | undefined;
  vi.stubGlobal("fetch", vi.fn(async (_url, options) => {
    bodySignal = options.signal;
    return new Response(new ReadableStream({ start(controller) {
      bodySignal!.addEventListener("abort", () => controller.error(new DOMException("aborted", "AbortError")));
    }}), {status:200});
  }));
  try {
    const result = synthesize({baseUrl:"http://127.0.0.1:9880",refAudioPath:"fixture.wav",promptText:"hi",text:"正文",signal:cancelled.signal});
    await new Promise(resolve=>setImmediate(resolve));
    cancelled.abort();
    await expect(result).rejects.toThrow(/aborted/);
    expect(bodySignal!.aborted).toBe(true);
  } finally { vi.unstubAllGlobals(); }
});

it("中文、日文、英文分别指定语言并返回完整单一 WAV，参考语言不随正文改变", async () => {
  const wav = Buffer.alloc(48);wav.write("RIFF");wav.writeUInt32LE(40,4);wav.write("WAVEfmt ",8);wav.writeUInt32LE(16,16);
  wav.writeUInt16LE(1,20);wav.writeUInt16LE(1,22);wav.writeUInt32LE(16000,24);wav.writeUInt32LE(32000,28);
  wav.writeUInt16LE(2,32);wav.writeUInt16LE(16,34);wav.write("data",36);wav.writeUInt32LE(4,40);
  const calls:Record<string,unknown>[]=[];
  vi.stubGlobal("fetch",vi.fn(async(_url,opts)=>{calls.push(JSON.parse(opts.body));return new Response(wav,{status:200});}));
  try {
    const result=await synthesize({baseUrl:"http://127.0.0.1:9887",refAudioPath:"fixture.wav",promptText:"参考文本",text:"中文短句，お疲れ様です，Hello world!"});
    expect(calls.map(c=>c.text_lang)).toEqual(["all_zh","all_ja","en"]);
    expect(calls.map(c=>c.prompt_lang)).toEqual(["zh","zh","zh"]);
    expect(calls.map(c=>c.text).join("")).toBe("中文短句，お疲れ様です，Hello world!");
    expect(result.audio.readUInt32LE(40)).toBe(12);
    expect(result.audio.length).toBe(56);
  }finally{vi.unstubAllGlobals();}
});
