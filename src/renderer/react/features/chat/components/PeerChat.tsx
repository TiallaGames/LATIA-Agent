import { DesktopAiUsage } from "./DesktopAiUsage";
import { useEffect, useMemo, useState } from "react";
import { Button, Input } from "antd";
import { ArrowUp, MonitorSmartphone } from "lucide-react";
import { ChatMessageList, type ChatMessageItem } from "./ChatMessageList";
import {
  usePeerMessages,
  usePeerWorkspace,
  type PeerCall,
  type PeerWorkspace,
} from "./PeerSessions";
import type { ClientDevice } from "../../../../../preload/device-link";
const call: PeerCall = async (peer, action, params) => {
  if (!window.llatia?.devices) throw Error();
  return (await window.llatia.devices(action, { ...params, peer })) as Awaited<
    ReturnType<PeerCall>
  >;
};
export function useDesktopPeers(open: () => void) {
  const [roster, set] = useState({ owner: "", peers: [] as ClientDevice[] });
  useEffect(() => {
    const device = window.llatia?.devices;
    if (!device) return;
    let stopped = false,
      timer = 0,
      epoch = 0;
    async function poll() {
      const version = ++epoch;
      try {
        const status = await device!("status");
        if (stopped || version !== epoch) return;
        const next = { owner: status.owner || "", peers: status.peers || [] };
        set((old) =>
          JSON.stringify(old) === JSON.stringify(next) ? old : next,
        );
      } catch {
        if (!stopped && version === epoch) set({ owner: "", peers: [] });
      } finally {
        if (!stopped && version === epoch)
          timer = window.setTimeout(poll, 3000);
      }
    }
    void poll();
    const off = window.llatia?.onAccountChanged?.(() => {
      clearTimeout(timer);
      set({ owner: "", peers: [] });
      void poll();
    });
    return () => {
      stopped = true;
      clearTimeout(timer);
      off?.();
    };
  }, []);
  return usePeerWorkspace(roster.owner, roster.peers, call, open);
}
export function PeerChat({
  workspace: w,
  preferredAddress,
}: {
  workspace: PeerWorkspace;
  preferredAddress: string;
}) {
  const active = w.active!,
    session = active.session;
  const m = usePeerMessages(w);
  const messages = useMemo(
    () =>
      m.rows.map((row, i): ChatMessageItem => ({
        id: row.id || "peer-" + i,
        role: row.role,
        content: row.text,
        sticker: row.sticker,
        reasoning: row.thought,
        toolExecutions: row.tools?.map((t) => ({
          id: t.id,
          name: t.title,
          status:
            t.state === "success"
              ? "success"
              : t.state === "error"
                ? "error"
                : "running",
          result: t.text,
        })),
      })),
    [m.rows],
  );
  const mode =
    session.mode === "work" ||
    session.mode === "learn" ||
    session.mode === "code"
      ? session.mode
      : "chat";
  return (
    <main className="cy-page-main cy-workspace has-messages peer-workspace">
      <header className="cy-workspace-titlebar">
        <MonitorSmartphone size={16} />
        <span className="cy-workspace-titlebar__title">
          {active.name} ·{" "}
          {w.group?.sessions.find((s) => s.id === session.id)?.title ||
            session.title}
        </span>
        {m.more && (
          <Button
            type="text"
            loading={m.loading}
            onClick={() => void m.earlier()}
          >
            更早消息
          </Button>
        )}
        <Button type="text" onClick={w.reset}>
          返回本机
        </Button>
      </header>
      {messages.length ? (
        <ChatMessageList
          messages={messages}
          mode={mode}
          preferredAddress={preferredAddress}
        />
      ) : (
        <div style={{ flex: 1 }} />
      )}
      <div className="peer-composer">
        <small role="status">
          {m.status || "已连接"} · {active.name}
        </small>
        <div>
          <Input.TextArea
            maxLength={12000}
            autoSize={{ minRows: 2, maxRows: 7 }}
            value={m.draft.text}
            disabled={m.draft.busy}
            placeholder={"发送到 " + active.name + " 的会话"}
            onChange={(e) => m.update({ text: e.target.value })}
            onPressEnter={(e) => {
              if (!e.shiftKey && !e.nativeEvent.isComposing) {
                e.preventDefault();
                void m.send();
              }
            }}
          />
          <Button
            type="primary"
            shape="circle"
            size="large"
            aria-label="发送"
            loading={m.draft.busy}
            disabled={!m.online || !m.draft.text.trim()}
            onClick={() => void m.send()}
          >
            <ArrowUp size={18} />
          </Button>
        </div>
        <DesktopAiUsage refreshKey={m.draft.busy} />
      </div>
    </main>
  );
}
