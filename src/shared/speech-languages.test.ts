import { it, expect } from "vitest";
import { splitSpeechLanguages } from "./speech-languages";

it.each([
  [
    "今天的任务完成了，お疲れ様です！See you tomorrow.",
    ["all_zh", "all_ja", "en"],
  ],
  [
    "请打开 OpenAI API，然后运行测试。明日は日本語です。",
    ["all_zh", "en", "all_zh", "all_ja"],
  ],
  ["版本3.14可以用，「ｺﾝﾆﾁﾊ」。Hello, world!", ["all_zh", "all_ja", "en"]],
  ["你好，今天很好。继续聊天！", ["all_zh"]],
])("按标点与英文词组规划混读：%s", (text, languages) => {
  const segments = splitSpeechLanguages(text as string);
  expect(segments.map((s) => s.language)).toEqual(languages);
  expect(segments.map((s) => s.text).join("")).toBe(text);
});
it("假名和相邻日语汉字不被逐字拆开", () => {
  expect(splitSpeechLanguages("明日は日本語を勉強します。")).toEqual([
    { text: "明日は日本語を勉強します。", language: "all_ja" },
  ]);
});
