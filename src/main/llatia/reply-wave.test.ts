import { it, expect } from "vitest";
import { normalizeReplyWave, joinReplyWaves } from "./reply-wave";
function wave(rate: number, channels: number, samples: number[]) {
  const b = Buffer.alloc(44 + samples.length * 2);
  b.write("RIFF");
  b.writeUInt32LE(b.length - 8, 4);
  b.write("WAVEfmt ", 8);
  b.writeUInt32LE(16, 16);
  b.writeUInt16LE(1, 20);
  b.writeUInt16LE(channels, 22);
  b.writeUInt32LE(rate, 24);
  b.writeUInt32LE(rate * channels * 2, 28);
  b.writeUInt16LE(channels * 2, 32);
  b.writeUInt16LE(16, 34);
  b.write("data", 36);
  b.writeUInt32LE(samples.length * 2, 40);
  samples.forEach((n, i) => b.writeInt16LE(n, 44 + i * 2));
  return b;
}
it("32k立体声变为16k单声道，保留时长且合并PCM而非RIFF容器", () => {
  const source = wave(
    32000,
    2,
    [1000, 3000, 2000, 4000, 3000, 5000, 4000, 6000],
  );
  const a = normalizeReplyWave(source);
  expect(a.readUInt32LE(24)).toBe(16000);
  expect(a.readUInt16LE(22)).toBe(1);
  expect(a.readUInt32LE(40)).toBe(4);
  expect(a.readInt16LE(44)).toBe(2500);
  expect(a.readInt16LE(46)).toBe(4500);
  const b = joinReplyWaves([a, a]);
  expect(b.readUInt32LE(40)).toBe(8);
  expect(b.length).toBe(52);
});
it("截断和非PCM音频不进入播放缓存", () => {
  expect(() =>
    normalizeReplyWave(wave(16000, 1, [1, 2]).subarray(0, 46)),
  ).toThrow();
  const b = wave(16000, 1, [1, 2]);
  b.writeUInt16LE(3, 20);
  expect(() => normalizeReplyWave(b)).toThrow(/PCM16/);
});
it("去掉长前导底噪，保留轻声起音前90毫秒、句尾和回听时长", () => {
  const source = wave(16000, 1, [...Array(11200).fill(12), -51, 16384, 0, 0]);
  const a = normalizeReplyWave(source, true);
  expect(a.readUInt32LE(40)).toBe(1444 * 2);
  expect(a.readInt16LE(44 + 1440 * 2)).toBe(-51);
  expect(joinReplyWaves([a])).toEqual(a);
});
it("保留无声、开头已发声和长停顿的音频", () => {
  for (const samples of [[0, 0], [50, 400, 200], [...Array(21000).fill(0), 400]]) {
    const w = wave(16000, 1, samples);
    expect(normalizeReplyWave(w, true).equals(w)).toBe(true);
  }
});
