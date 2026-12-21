import { describe, expect, it } from "vitest";
import { uiText } from "./ui-text";

describe("uiText", () => {
  it("returns localized tray and window labels", () => {
    expect(uiText("tray.openChat", "zh-CN")).toBe("打开聊天窗口");
    expect(uiText("tray.openChat", "en")).toBe("Open chat");
    expect(uiText("tray.openChat", "ja-JP")).toBe("チャットを開く");
    expect(uiText("window.workspace", "en")).toBe("LLATIA · Workspace");
  });

  it("interpolates variables and falls back to Chinese for unknown locales", () => {
    expect(uiText("toast.taskFinished", "en", { title: "Nightly" })).toBe("“Nightly” finished");
    expect(uiText("session.new", "fr")).toBe("新对话");
  });
});
