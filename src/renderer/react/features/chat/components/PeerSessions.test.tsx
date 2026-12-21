// @vitest-environment jsdom
import React, { act } from "react";
import { createRoot, type Root } from "react-dom/client";
import { beforeEach, afterEach, expect, it, vi } from "vitest";
import {
  usePeerWorkspace,
  PeerGroups,
  usePeerMessages,
  DeviceHistory,
  type PeerWorkspace,
  type PeerCall,
} from "./PeerSessions";

const devices = [
  { id: "a", name: "PC", type: "pc" as const, platform: "Windows" },
  { id: "b", name: "Phone", type: "phone" as const, platform: "Android" },
];
let root: Root,
  el: HTMLDivElement,
  ws: PeerWorkspace,
  chat: ReturnType<typeof usePeerMessages>;
const call = vi.fn<PeerCall>();
function Content({ value }: { value: PeerWorkspace }) {
  chat = usePeerMessages(value);
  return <output>{chat.rows.map((r) => r.text).join("/")}</output>;
}
function Fixture({ peers = devices, owner = "account" }) {
  ws = usePeerWorkspace(owner, peers, call, () => {});
  return (
    <>
      <PeerGroups workspace={ws} />
      {ws.active && <Content key={ws.key} value={ws} />}
      <DeviceHistory peers={peers} owner={owner} />
    </>
  );
}
beforeEach(() => {
  Object.assign(globalThis, { IS_REACT_ACT_ENVIRONMENT: true });
  localStorage.clear();
  el = document.createElement("div");
  root = createRoot(el);
  call.mockReset().mockImplementation(async (id, op) => {
    if (op === "sessions")
      return {
        deviceKey: id === "b" ? "phone" : "pc",
        sessions: [{ id: "same", title: id, mode: "chat" }],
      };
    if (op === "create")
      return { id: "created", mode: "chat", title: "created" };
    if (op === "send") return { task: "sent" };
    return { rows: [{ role: "user", text: "private-" + id }] };
  });
});
afterEach(async () => {
  await act(async () => root.unmount());
  localStorage.clear();
});
it("切换同名会话时按设备隔离内容、草稿和发送目标", async () => {
  await act(async () => root.render(<Fixture />));
  expect(el.querySelectorAll(".peer-row")).toHaveLength(2);
  const click = async (i: number) =>
    act(async () =>
      el.querySelectorAll<HTMLButtonElement>(".peer-row")[i].click(),
    );
  await click(0);
  await act(async () => chat.update({ text: "pc draft" }));
  await click(1);
  expect(chat.draft.text).toBe("");
  expect(el.querySelector("output")?.textContent).toBe("private-b");
  await act(async () => chat.update({ text: "phone message" }));
  await act(async () => chat.send());
  expect(call).toHaveBeenCalledWith(
    "b",
    "send",
    expect.objectContaining({ text: "phone message", session: "same" }),
  );
  await click(0);
  expect(chat.draft.text).toBe("pc draft");
  expect(chat.draft.task).toBe("");
});
it("离线不发送，恢复后只使用新连接，不向其他账号泄露历史", async () => {
  await act(async () => root.render(<Fixture />));
  await act(async () => ws.open(ws.groups[0], ws.groups[0].sessions[0]));
  await act(async () => chat.update({ text: "draft" }));
  await act(async () => root.render(<Fixture peers={[]} />));
  expect(el.querySelector(".peer-history")?.textContent).toContain("Windows");
  await act(async () => chat.send());
  expect(call.mock.calls.filter((c) => c[1] === "send")).toHaveLength(0);
  await act(async () =>
    root.render(<Fixture peers={[{ ...devices[0], id: "reconnected" }]} />),
  );
  expect(chat.online).toBe(true);
  expect(chat.draft.text).toBe("draft");
  await act(async () => chat.send());
  expect(call).toHaveBeenCalledWith("reconnected", "send", expect.anything());
  expect(JSON.stringify(localStorage)).not.toContain("private-");
  await act(async () => root.render(<Fixture owner="other" peers={[]} />));
  expect(ws.active).toBeUndefined();
  expect(el.textContent).not.toContain("Windows");
});
it("直接新建手机聊天并打开主会话，设备离线时不切到另一台", async () => {
  await act(async () => root.render(<Fixture />));
  await act(async () =>
    el
      .querySelector<HTMLButtonElement>('[aria-label="在 Phone 新建聊天"]')!
      .click(),
  );
  expect(call).toHaveBeenCalledWith("b", "create", { mode: "chat" });
  expect(ws.active?.session.id).toBe("created");
  await act(async () => root.render(<Fixture peers={[devices[0]]} />));
  expect(chat.online).toBe(false);
  expect(ws.active?.name).toBe("Phone");
});
