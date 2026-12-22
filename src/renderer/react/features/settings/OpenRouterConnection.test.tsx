// @vitest-environment jsdom
import React, { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { afterEach, expect, it, vi } from "vitest";
import { OpenRouterConnection } from "./OpenRouterConnection";

vi.mock("../../i18n", () => ({ useTranslation: () => ({ t: (key: string) => key }) }));
let root: Root | undefined;
let host: HTMLDivElement;
afterEach(async () => { if (root) await act(async () => root!.unmount()); root = undefined; host?.remove(); vi.unstubAllGlobals(); vi.useRealTimers(); });
function render(node: React.ReactNode) {
  (globalThis as any).IS_REACT_ACT_ENVIRONMENT = true;
  host = document.createElement("div"); document.body.append(host);
  root = createRoot(host); root.render(node);
  return { unmount() { root!.unmount(); root = undefined; } };
}
const screen = { getByText(text: string) { const element = [...host.querySelectorAll("span,p,div,button")].find(el => el.textContent === text && !el.children.length); if (!element) throw Error("Missing element " + text); return element as HTMLElement; } };
const fireEvent = { click(element: HTMLElement) { element.dispatchEvent(new MouseEvent("click", { bubbles: true })); } };

function setup() {
  const invoke = vi.fn(async (method: string) => {
    if (method === "provider.accounts") return [];
    if (method === "provider.login") return { sessionId: "login-1", browserUrl: "https://openrouter.ai/auth?state=example" };
    if (method === "provider.login.poll") return { status: "approved" };
    return true;
  });
  const openExternal = vi.fn(async () => ({ ok: true }));
  Object.assign(window, { llatia: { connect: vi.fn(async () => {}), invoke }, system: { openExternal } });
  return { invoke, openExternal };
}

it("opens the provider authorization and refreshes only after approval, without inference or purchases", async () => {
  vi.useFakeTimers();
  const { invoke, openExternal } = setup();
  const completed = vi.fn();
  await act(async () => { render(<OpenRouterConnection onConnected={completed} />); });
  await act(async () => {});
  await act(async () => fireEvent.click(screen.getByText("openrouter.login")));
  expect(openExternal).toHaveBeenCalledWith("https://openrouter.ai/auth?state=example");
  expect(completed).not.toHaveBeenCalled();
  await act(async () => { await vi.advanceTimersByTimeAsync(1100); });
  expect(completed).toHaveBeenCalledOnce();
  expect(screen.getByText("openrouter.connected")).toBeTruthy();
  expect(invoke.mock.calls.every(([method]) => ["provider.accounts", "provider.login", "provider.login.poll", "provider.login.cancel"].includes(method))).toBe(true);
});

it("cancels a pending login when leaving the page", async () => {
  vi.useFakeTimers();
  const { invoke } = setup();
  let view: ReturnType<typeof render>;
  await act(async () => { view = render(<OpenRouterConnection />); });
  await act(async () => {});
  await act(async () => fireEvent.click(screen.getByText("openrouter.login")));
  await act(async () => view!.unmount());
  expect(invoke).toHaveBeenCalledWith("provider.login.cancel", { sessionId: "login-1" });
});

it("cancels the backend listener when the browser cannot open", async () => {
  const { invoke, openExternal } = setup();
  openExternal.mockResolvedValue({ ok: false });
  await act(async () => { render(<OpenRouterConnection />); });
  await act(async () => {});
  await act(async () => fireEvent.click(screen.getByText("openrouter.login")));
  expect(invoke).toHaveBeenCalledWith("provider.login.cancel", { sessionId: "login-1" });
  expect(screen.getByText("openrouter.failed")).toBeTruthy();
});

it("removes local authorization through the backend without revoking or purchasing anything remotely", async () => {
  vi.useFakeTimers();
  const { invoke, openExternal } = setup();
  await act(async () => { render(<OpenRouterConnection />); });
  await act(async () => fireEvent.click(screen.getByText("openrouter.login")));
  await act(async () => { await vi.advanceTimersByTimeAsync(1100); });
  await act(async () => fireEvent.click(screen.getByText("openrouter.disconnect")));
  expect(invoke).toHaveBeenCalledWith("provider.disconnect", { providerId: "openrouter" });
  expect(openExternal).toHaveBeenCalledTimes(1);
  expect(host.textContent).not.toContain("openrouter.connected");
});
