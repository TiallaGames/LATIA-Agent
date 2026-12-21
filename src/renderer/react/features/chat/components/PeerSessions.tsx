import { useState, useEffect, useRef, useCallback, useMemo } from "react";
import {
  Monitor,
  Smartphone,
  ChevronDown,
  ChevronRight,
  Plus,
  SquareTerminal,
} from "lucide-react";
import type { ClientDevice } from "../../../../../preload/device-link";
import "./PeerSessions.css";

type Session = { id: string; title: string; mode: string };
export type PeerRow = {
  id?: string;
  role: "user" | "assistant";
  text: string;
  thought?: string;
  sticker?: string;
  tools?: { id: string; title: string; state: string; text: string }[];
};
type Reply = Partial<Session> & {
  controls?: {permission:string;effort:string;efforts:string[];model:string};
  sessions?: Session[];
  deviceKey?: string;
  rows?: PeerRow[];
  task?: string;
  more?: boolean;
};
export type PeerCall = (
  id: string,
  action: string,
  data?: Record<string, unknown>,
) => Promise<Reply>;
type Group = ClientDevice & {
  key: string;
  sessions: Session[];
  error?: string;
  loading?: boolean;
  more?: boolean;
};
type Selection = {
  owner: string;
  key: string;
  peer: string;
  name: string;
  session: Session;
};
type Seen = Pick<Group, "key" | "name" | "type" | "platform"> & { at: number };
const storage = (owner: string) => "latia.seenDevices:" + owner;
function past(owner: string): Seen[] {
  try {
    const data = JSON.parse(localStorage.getItem(storage(owner)) || "[]");
    return Array.isArray(data)
      ? data
          .filter(
            (d) =>
              d &&
              typeof d.name === "string" &&
              typeof d.key === "string" &&
              Number.isFinite(d.at),
          )
          .slice(0, 40)
      : [];
  } catch {
    return [];
  }
}
function fallback(d: ClientDevice) {
  return JSON.stringify([d.type, d.platform, d.name]);
}
function remember(owner: string, groups: Group[]) {
  if (!owner || !groups.length) return;
  const seen = past(owner),
    now = Date.now();
  for (const { name, type, platform, key, loading } of groups) {
    if (loading) continue;
    const old = seen.find((x) => x.key === key);
    if (old && now - old.at < 60000 && old.name === name) continue;
    seen.unshift({ name, type, platform, key, at: now });
  }
  try {
    localStorage.setItem(
      storage(owner),
      JSON.stringify(
        seen
          .filter((d, i) => seen.findIndex((x) => d.key === x.key) === i)
          .slice(0, 40),
      ),
    );
  } catch {}
}
export function DeviceHistory({
  owner,
  peers,
}: {
  owner?: string;
  peers: ClientDevice[];
}) {
  if (!owner) return null;
  const history = past(owner).filter(
    (d) => !peers.some((p) => fallback(p) === fallback({ ...d, id: "" })),
  );
  return (
    <div className="peer-history">
      <b>历史设备</b>
      {history.length ? (
        history.map((d) => (
          <div key={d.key}>
            {d.type === "phone" ? (
              <Smartphone size={16} />
            ) : (
              <Monitor size={16} />
            )}
            <span>
              {d.name} · {d.platform}
            </span>
            <small>上次在线 {new Date(d.at).toLocaleString()}</small>
          </div>
        ))
      ) : (
        <small>暂无离线设备记录</small>
      )}
    </div>
  );
}

export function usePeerWorkspace(
  owner: string,
  peers: ClientDevice[],
  call: PeerCall,
  onOpen: () => void,
) {
  const [snapshot, setSnapshot] = useState<{ owner: string; groups: Group[] }>({
    owner: "",
    groups: [],
  });
  const [selection, select] = useState<Selection>();
  const [refresh, reload] = useState(0);
  const [limits, setLimits] = useState<Record<string, number>>({});
  const change = useRef(0);
  const roster = JSON.stringify(peers);
  const reset = useCallback(() => {
    change.current++;
    select(undefined);
  }, []);
  const drafts = useMemo(
    () =>
      new Map<
        string,
        {
          text: string;
          sticker: string;
          task: string;
          spoken: string;
          busy: boolean;
        }
      >(),
    [owner],
  );
  useEffect(() => {
    reset();
    setLimits({});
  }, [owner, reset]);
  useEffect(() => {
    let closed = false;
    const timers = new Map<string, number>();
    const list: ClientDevice[] = JSON.parse(roster);
    setSnapshot((old) => ({
      owner,
      groups: list.map(
        (d) =>
          (old.owner === owner && old.groups.find((g) => g.id === d.id)) || {
            ...d,
            key: d.id,
            sessions: [],
            loading: true,
          },
      ),
    }));
    async function load(d: ClientDevice) {
      try {
        const sessions: Session[] = [];
        let result: Reply;
        do {
          result = await call(d.id, "sessions", { offset: sessions.length });
          if (closed) return;
          if (!Array.isArray(result.sessions)) throw Error();
          sessions.push(...result.sessions);
        } while (
          result.more &&
          result.sessions.length &&
          sessions.length < (limits[d.id] || 100)
        );
        const group: Group = {
          ...d,
          key: result.deviceKey || fallback(d),
          sessions,
          more: result.more,
        };
        remember(owner, [group]);
        setSnapshot((old) => ({
          ...old,
          groups: old.groups.map((g) => (g.id === d.id ? group : g)),
        }));
      } catch {
        if (!closed) {
          remember(owner, [{ ...d, key: fallback(d), sessions: [] }]);
          setSnapshot((old) => ({
            ...old,
            groups: old.groups.map((g) =>
              g.id === d.id
                ? { ...g, loading: false, error: "会话暂不可用", sessions: [] }
                : g,
            ),
          }));
        }
      } finally {
        if (!closed)
          timers.set(
            d.id,
            window.setTimeout(
              () => void load(d),
              document.hidden ? 30000 : 11000,
            ),
          );
      }
    }
    if (owner) list.forEach((d) => void load(d));
    return () => {
      closed = true;
      timers.forEach((t) => window.clearTimeout(t));
    };
  }, [owner, roster, call, refresh, limits]);
  const groups =
    snapshot.owner === owner
      ? snapshot.groups.filter((g) => peers.some((p) => p.id === g.id))
      : [];
  const active = selection?.owner === owner ? selection : undefined;
  const group =
    active &&
    groups.find(
      (g) =>
        !g.error &&
        (g.id === active.peer ||
          (g.key === active.key &&
            (!g.key.startsWith("[") ||
              g.sessions.some((s) => s.id === active.session.id)))),
    );
  function open(g: Group, session: Session) {
    change.current++;
    select({ owner, key: g.key, peer: g.id, name: g.name, session });
    onOpen();
  }
  async function create(g: Group, mode: string) {
    const rev = ++change.current;
    const result = await call(g.id, "create", { mode });
    if (!result.id) throw Error();
    const session = {
      id: result.id,
      title: result.title || "新会话",
      mode: result.mode || mode,
    };
    setSnapshot((old) => ({
      ...old,
      groups: old.groups.map((x) =>
        x.id === g.id
          ? {
              ...x,
              sessions: [
                session,
                ...x.sessions.filter((s) => s.id !== session.id),
              ],
            }
          : x,
      ),
    }));
    if (rev === change.current) open(g, session);
    reload((i) => i + 1);
  }
  const key = JSON.stringify([owner, active?.key, active?.session.id]);
  return {
    groups,
    active,
    group,
    key,
    drafts,
    call,
    open,
    create,
    reset,
    more: (id: string) =>
      setLimits((old) => ({ ...old, [id]: (old[id] || 100) + 100 })),
  };
}
export type PeerWorkspace = ReturnType<typeof usePeerWorkspace>;
export function PeerGroups({ workspace: w }: { workspace: PeerWorkspace }) {
  const [fold, setFold] = useState<Record<string, boolean>>({});
  const [busy, setBusy] = useState("");
  const [error, setError] = useState("");
  const [expanded, setExpanded] = useState<Record<string, boolean>>({});
  if (!w.groups.length) return null;
  async function create(g: Group, mode: string) {
    if (busy) return;
    setBusy(g.id);
    setError("");
    try {
      await w.create(g, mode);
      setFold((x) => ({ ...x, [g.id]: false }));
    } catch {
      setError(g.id);
    } finally {
      setBusy("");
    }
  }
  return (
    <div className="peer-groups">
      {w.groups.map((g) => {
        const short = !expanded[g.id] && g.sessions.length > 5;
        const visible = short ? g.sessions.slice(0, 5) : g.sessions;
        const current = g.id === w.group?.id ? w.active?.session.id : undefined;
        if (short && current && !visible.some((s) => s.id === current)) {
          const selected = g.sessions.find((s) => s.id === current);
          if (selected) visible.push(selected);
        }
        return (
          <section key={g.id}>
            <div className="peer-heading">
              <button
                type="button"
                aria-expanded={!fold[g.id]}
                onClick={() => setFold((x) => ({ ...x, [g.id]: !x[g.id] }))}
              >
                {fold[g.id] ? (
                  <ChevronRight size={13} />
                ) : (
                  <ChevronDown size={13} />
                )}
                {g.type === "phone" ? (
                  <Smartphone size={15} />
                ) : (
                  <Monitor size={15} />
                )}
                <span title={g.name}>{g.name}</span>
                <small>{g.platform}</small>
              </button>
              {["chat", ...(g.type === "pc" ? ["work"] : [])].map((mode) => {
                const title =
                  "在 " +
                  g.name +
                  (mode === "chat" ? " 新建聊天" : " 新建 Agent 任务");
                return (
                  <button
                    type="button"
                    title={title}
                    aria-label={title}
                    disabled={!!busy || !!g.error || g.loading}
                    key={mode}
                    onClick={() => void create(g, mode)}
                  >
                    {mode === "chat" ? (
                      <Plus size={17} />
                    ) : (
                      <SquareTerminal size={16} />
                    )}
                  </button>
                );
              })}
            </div>
            {error === g.id && (
              <small role="alert">未确认创建，请检查设备及客户端版本。</small>
            )}
            {!fold[g.id] && (
              <>
                {!g.sessions.length && (
                  <small>
                    {g.error || (g.loading ? "正在同步…" : "暂无会话")}
                  </small>
                )}
                {visible.map((s) => (
                  <button
                    type="button"
                    key={s.id}
                    className="peer-row"
                    aria-current={s.id === current ? "page" : undefined}
                    onClick={() => w.open(g, s)}
                  >
                    <span>{s.title || "未命名会话"}</span>
                    <small>
                      {
                        (
                          {
                            chat: "聊天",
                            work: "工作",
                            learn: "学习",
                            code: "编程",
                          } as Record<string, string>
                        )[s.mode]
                      }
                    </small>
                  </button>
                ))}
                {g.sessions.length > 5 && (
                  <button
                    type="button"
                    className="peer-more"
                    onClick={() =>
                      setExpanded((x) => ({ ...x, [g.id]: !x[g.id] }))
                    }
                  >
                    {short ? "展开全部 " + g.sessions.length + " 条" : "收起"}
                  </button>
                )}
                {!short && g.more && (
                  <button
                    type="button"
                    className="peer-more"
                    onClick={() => w.more(g.id)}
                  >
                    加载更多
                  </button>
                )}
              </>
            )}
          </section>
        );
      })}
    </div>
  );
}

const states: Record<string, string> = {
  completed: "任务已完成",
  failed: "任务失败，请检查该设备的模型和会话",
  cancelled: "已取消",
  interrupted: "任务中断",
  rejected: "未获批准",
};
export function usePeerMessages(
  w: PeerWorkspace,
  speak?: (row: PeerRow, signal: AbortSignal) => Promise<void>,
) {
  const active = w.active!,
    session = active.session.id,
    id = w.group?.id;
  if (!w.drafts.has(w.key))
    w.drafts.set(w.key, {
      text: "",
      sticker: "",
      task: "",
      spoken: "",
      busy: false,
    });
  const draft = w.drafts.get(w.key)!;
  const [, refresh] = useState(0);
  const update = (change: Partial<typeof draft>) => {
    Object.assign(draft, change);
    refresh((n) => n + 1);
  };
  const [rows, setRows] = useState<PeerRow[]>([]);
  const [more, setMore] = useState(false);
  const oldestLoaded = useRef(false);
  const [status, setStatus] = useState("正在同步…");
  const [error, setError] = useState("");
  const [loading, setLoading] = useState(false);
  const [syncError, setSyncError] = useState("");
  const { call } = w;
  const task = draft.task;
  useEffect(() => {
    if (!id) return;
    let closed = false,
      timer = 0;
    const controller = new AbortController();
    async function poll(peer: string) {
      try {
        const result = await call(peer, "history", { session, task });
        if (closed || draft.task !== task) return;
        const page = result.rows || [];
        const last = page.at(-1);
        const state = result.task || "";
        setSyncError("");
        if (
          task &&
          speak &&
          last?.role === "assistant" &&
          localStorage.getItem("autoVoice") !== "off"
        ) {
          if (state === "completed" && draft.spoken !== task) {
            setStatus("正在准备语音…");
            await speak(last, controller.signal);
            if (closed) return;
            draft.spoken = task;
          } else if (!states[state] && page.at(-2)?.role === "user") page.pop();
        }
        setStatus(
          task
            ? states[state] || (state ? "正在执行任务…" : "已提交到设备")
            : page.length
              ? ""
              : "发送第一条消息",
        );
        setRows((old) => {
          const index = page[0]?.id
            ? old.findIndex((row) => row.id === page[0].id)
            : -1;
          const next = index > 0 ? [...old.slice(0, index), ...page] : page;
          return JSON.stringify(next) === JSON.stringify(old) ? old : next;
        });
        if (!result.more) setMore(false);
        else if (!oldestLoaded.current) setMore(true);
      } catch {
        if (!closed)
          setSyncError("同步失败，请检查会话是否存在或设备是否允许访问。");
      } finally {
        if (!closed)
          timer = window.setTimeout(
            () => void poll(peer),
            document.hidden ? 10000 : 2600,
          );
      }
    }
    void poll(id);
    return () => {
      closed = true;
      clearTimeout(timer);
      controller.abort();
    };
  }, [id, session, task, call, speak, draft]);
  async function earlier() {
    if (!id || loading) return;
    setLoading(true);
    try {
      const page = await call(id, "history", { session, offset: rows.length });
      setRows((old) => [
        ...(page.rows || []).filter(
          (r) => !r.id || !old.some((m) => m.id === r.id),
        ),
        ...old,
      ]);
      oldestLoaded.current = !page.more;
      setMore(!!page.more);
    } catch {
      setError("无法加载更早的消息");
    } finally {
      setLoading(false);
    }
  }
  async function send() {
    if (!id || draft.busy || (!draft.text.trim() && !draft.sticker)) return;
    update({ busy: true });
    setError("");
    try {
      const sent = await call(id, "send", {
        session,
        text: draft.text,
        sticker: draft.sticker,
      });
      if (!sent.task) throw Error();
      update({ text: "", sticker: "", task: sent.task });
      setStatus("已提交到设备");
    } catch {
      setError("发送未确认，请检查该设备的会话后再试。");
    } finally {
      update({ busy: false });
    }
  }
  return {
    rows,
    draft,
    update,
    send,
    more,
    earlier,
    loading,
    online: !!id,
    status: !id ? "设备离线，等待重连…" : error || syncError || status,
  };
}
