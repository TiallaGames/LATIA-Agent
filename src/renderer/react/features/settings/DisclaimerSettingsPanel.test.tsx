import React from "react";
import { readFileSync } from "node:fs";
import { renderToStaticMarkup } from "react-dom/server";
import i18next from "i18next";
import { afterEach, describe, expect, it } from "vitest";
import en from "../../i18n/en.json";
import ja from "../../i18n/ja-JP.json";
import zh from "../../i18n/zh-CN.json";
import { DisclaimerSettingsPanel } from "./DisclaimerSettingsPanel";

afterEach(async () => { await i18next.changeLanguage("zh-CN"); });

const documents = { en, "ja-JP": ja, "zh-CN": zh };

describe("使用说明与本地化", () => {
  it.each(Object.keys(documents) as Array<keyof typeof documents>)("%s 展示 LATIA 说明，并保留上游许可来源", async (locale) => {
    await i18next.changeLanguage(locale);
    const html = renderToStaticMarkup(<DisclaimerSettingsPanel />);
    const terms = documents[locale].settingsPage.disclaimer;
    expect(terms.sections).toHaveLength(6);
    expect(html.match(/<article/g)).toHaveLength(6);
    expect(html.match(/<h2>/g)).toHaveLength(6);
    expect(html).toContain("MIT");
    expect(html).toContain("THIRD_PARTY_NOTICES.md");
    expect(html).toContain('href="https://github.com/Playa-Cyrene/Cyrene-Agent"');
    expect(html).toContain('href="https://github.com/TiallaGames/LLATIA"');
    expect(html).toContain('href="https://tialla.org/"');
    expect(html.replace(/<[^>]*>/g, "")).not.toContain("settingsPage.disclaimer.");
    expect(html).not.toMatch(/ky2569ly@gmail.com|Liang_zh_@outlook.com|space.bilibili.com/);
    expect(html).toContain('rel="noopener noreferrer"');
  });

  it.each(Object.keys(documents) as Array<keyof typeof documents>)("%s 应用中的条款与随仓文档逐段一致", (locale) => {
    const terms = documents[locale].settingsPage.disclaimer;
    const markdown = [`# ${terms.heading}`, ...terms.sections.flatMap(section => [
      `## ${section.title}`,
      ...section.blocks.map(block => {
        if (block.kind === "list") return (block as { items: string[] }).items.map(item => `- ${item}`).join("\n");
        const text = (block as { text: string }).text;
        return block.kind === "heading" ? `### ${text}` : text;
      }),
    ])].join("\n\n") + "\n";
    const source = readFileSync(new URL(`../../../../../docs/disclaimer.${locale}.md`, import.meta.url), "utf8");
    // Windows 检出可能使用 CRLF；只归一化行尾，仍严格核对完整正文。
    expect(markdown).toBe(source.replace(/\r\n/g, "\n"));
  });

  it("明确当前的权限、账号与桌宠实现，不沿用上游维护者的服务承诺", async () => {
    await i18next.changeLanguage("zh-CN");
    const html = renderToStaticMarkup(<DisclaimerSettingsPanel />);
    expect(html).toContain("仍受操作系统权限");
    expect(html).toContain("账号令牌由后端保存");
    expect(html).toContain("未提供新的 Live2D 绑定模型");
    expect(html).not.toContain("7 个工作日");
  });

  it("译文中的标签只按文本显示，非 HTTPS/mailto 链接不成为可点击链接", async () => {
    const key = "settingsPage.disclaimer.sections.0.blocks.0.text";
    const original = (zh.settingsPage.disclaimer.sections[0].blocks[0] as { text: string }).text;
    await i18next.changeLanguage("zh-CN");
    i18next.addResource("zh-CN", "translation", key, '<img src=x onerror=alert(1)> [bad](javascript:alert) [local](file:///tmp/private) **notice**');
    try {
      const html = renderToStaticMarkup(<DisclaimerSettingsPanel />);
      expect(html).not.toContain("<img");
      expect(html).toContain("&lt;img");
      expect(html).not.toContain('href="javascript:');
      expect(html).not.toContain('href="file:');
      expect(html).toContain("<strong>notice</strong>");
    } finally {
      i18next.addResource("zh-CN", "translation", key, original);
    }
  });
});
