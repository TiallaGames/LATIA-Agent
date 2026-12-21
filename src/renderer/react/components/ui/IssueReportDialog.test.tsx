// @vitest-environment jsdom
import React, { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import i18next from "i18next";
import { afterEach, beforeEach, expect, it, vi } from "vitest";
import { IssueReportDialog } from "./IssueReportDialog";

let root: Root;
let host: HTMLDivElement;
const openExternal = vi.fn();

beforeEach(() => {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  vi.stubGlobal("system", { openExternal });
  openExternal.mockReset().mockResolvedValue({ ok: true });
  host = document.createElement("div");
  document.body.append(host);
  root = createRoot(host);
});

afterEach(async () => {
  await act(async () => root.unmount());
  host.remove();
  vi.unstubAllGlobals();
  await i18next.changeLanguage("zh-CN");
});

it.each(["zh-CN", "en", "ja-JP"])("%s 报告问题打开 LATIA Issues，且没有上游维护者的邮箱", async (locale) => {
  await i18next.changeLanguage(locale);
  await act(async () => root.render(<IssueReportDialog open onOpenChange={() => {}} />));
  await act(async () => document.querySelector<HTMLButtonElement>(".cy-issue-report__source-option")!.click());
  const contact = document.querySelector<HTMLAnchorElement>(".cy-issue-report__contact a")!;
  expect(contact.getAttribute("href")).toBe("https://github.com/TiallaGames/LLATIA/issues");
  expect(document.querySelector(".cy-issue-report__contacts")?.textContent).not.toContain("Liang_zh_@outlook.com");
  expect(document.querySelector(".cy-issue-report__contacts")?.textContent).not.toContain("ky2569ly@gmail.com");
  await act(async () => contact.click());
  expect(openExternal).toHaveBeenCalledOnce();
  expect(openExternal).toHaveBeenCalledWith("https://github.com/TiallaGames/LLATIA/issues");
});
