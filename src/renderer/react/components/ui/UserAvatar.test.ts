// @vitest-environment jsdom

import { act, createElement } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, describe, expect, it, vi } from "vitest";
import { UserAvatar } from "./UserAvatar";
import type { TiallaAccountState } from "../../../../shared/llatia";

Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true });
Object.assign(Element.prototype, { scrollIntoView: vi.fn() });

const roots: Root[] = [];

async function renderAvatar() {
  const host = document.createElement("div");
  document.body.append(host);
  const root = createRoot(host);
  roots.push(root);
  await act(async () => { root.render(createElement(UserAvatar)); });
  return host;
}

afterEach(async () => {
  await act(async () => { for (const root of roots) root.unmount(); });
  roots.length = 0;
  document.body.innerHTML = "";
  delete (window as Window & { user?: unknown }).user;
  delete (window as Window & { llatia?: unknown }).llatia;
  delete (window as Window & { settings?: unknown }).settings;
  vi.restoreAllMocks();
});

describe("TIALLA sidebar identity", () => {
  it("keeps a fresh login when the initial account snapshot arrives late, then handles logout", async () => {
    let resolveInitial!: (state: TiallaAccountState) => void;
    let changed!: (state: TiallaAccountState) => void;
    const openSection = vi.fn();
    Object.assign(window, {
      llatia: {
        invoke: vi.fn(() => new Promise<TiallaAccountState>(resolve => { resolveInitial = resolve; })),
        onAccountChanged: (listener: typeof changed) => { changed = listener; return () => {}; },
      },
      settings: { openSection, getGeneral: vi.fn(async () => ({})) },
    });
    const host = await renderAvatar();
    const signedOut: TiallaAccountState = { status: "signedOut", message: "Sign in" };
    await act(async () => changed({ status: "signedIn", message: "Signed in", profile: {
      uuid: "fixture", userid: "account-id", username: "TIALLA Account", displayName: "拉蒂娅的伙伴",
      avatarUrl: "/api/v1/users/fixture/icon", email: "fixture@example.invalid", isEmailVerified: true,
    } }));
    await act(async () => resolveInitial(signedOut));
    const trigger = host.querySelector<HTMLButtonElement>(".cy-user-avatar__trigger")!;
    expect(trigger.textContent).toContain("拉蒂娅的伙伴");
    expect(trigger.textContent).toContain("已登录");
    expect(trigger.querySelector("img")?.src).toBe("https://tialla.org/api/v1/users/fixture/icon");
    await act(async () => trigger.dispatchEvent(new MouseEvent("pointerdown", { bubbles: true, button: 0 })));
    const manage = Array.from(document.querySelectorAll<HTMLElement>('[role="menuitem"]'))
      .find(item => item.textContent?.includes("管理 TIALLA 账号"))!;
    expect(manage).toBeDefined();
    await act(async () => manage.click());
    expect(openSection).toHaveBeenCalledExactlyOnceWith("tialla");
    await act(async () => changed(signedOut));
    expect(trigger.textContent).toContain("登录 TIALLA");
    expect(trigger.textContent).not.toContain("拉蒂娅的伙伴");
    expect(trigger.querySelector("img")?.src).not.toContain("/api/v1/users/fixture/icon");
  });
});

describe("UserAvatar profile dialog", () => {
  it("opens the profile editor from the sidebar identity and loads existing profile data", async () => {
    Object.assign(window, {
      user: {
        getProfile: vi.fn(async () => ({
          nickname: "小昔", gender: "female", callPreference: "阿澄", birthday: "2000-06-18",
          defaultCity: "上海", timezone: "Asia/Shanghai", replyLanguage: "en",
        })),
        getAvatar: vi.fn(async () => null),
        onProfileChanged: vi.fn(() => () => {}),
        onAvatarChanged: vi.fn(() => () => {}),
        saveProfile: vi.fn(async () => ({ ok: true })),
        uploadAvatar: vi.fn(async () => ({ avatarPath: null })),
      },
    });

    const host = await renderAvatar();
    const trigger = host.querySelector<HTMLButtonElement>(".cy-user-avatar__trigger");
    expect(trigger).not.toBeNull();
    await act(async () => {
      trigger!.dispatchEvent(new MouseEvent("pointerdown", { bubbles: true, button: 0 }));
    });

    const profileMenuItem = Array.from(document.querySelectorAll<HTMLElement>('[role="menuitem"]'))
      .find((item) => item.textContent?.includes("我的信息"));
    expect(profileMenuItem).toBeDefined();
    await act(async () => { profileMenuItem!.click(); });

    const dialog = document.querySelector('[role="dialog"]');
    expect(dialog).not.toBeNull();
    expect(dialog?.textContent).toContain("我的信息");
    expect(dialog?.querySelector<HTMLInputElement>('input[name="nickname"]')?.value).toBe("小昔");
    expect(dialog?.querySelector<HTMLInputElement>('input[name="defaultCity"]')?.value).toBe("上海");
    const birthdayPicker = dialog?.querySelector<HTMLButtonElement>('[data-testid="birthday-picker"]');
    expect(birthdayPicker?.textContent).toContain("2000");
    await act(async () => { birthdayPicker!.click(); });
    expect(document.querySelector(".cy-user-profile__calendar-popover .rdp-root")).not.toBeNull();

    const timezone = dialog?.querySelector<HTMLButtonElement>('[aria-label="时区"]');
    expect(timezone).not.toBeNull();
    await act(async () => { timezone!.click(); });
    const tokyoOption = Array.from(document.querySelectorAll<HTMLElement>('[role="option"]')).find((option) => option.textContent?.includes("东京时间"));
    expect(tokyoOption).toBeDefined();
    await act(async () => { tokyoOption!.click(); });

    const save = Array.from(dialog!.querySelectorAll<HTMLButtonElement>("button")).find((button) => button.textContent?.trim() === "保存");
    await act(async () => { save!.click(); });
    expect((window as typeof window & { user: { saveProfile: ReturnType<typeof vi.fn> } }).user.saveProfile).toHaveBeenCalledWith({
      nickname: "小昔", gender: "female", callPreference: "阿澄", birthday: "2000-06-18",
      defaultCity: "上海", timezone: "Asia/Tokyo", replyLanguage: "en",
    });
  });
});
