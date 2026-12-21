import { useState, useEffect, useRef } from "react";
export type Controls = {
  permission: string;
  effort: string;
  efforts: string[];
  model: string;
};
const names: Record<string, string> = {
  inherit: "沿用本机",
  "read-only": "只读",
  manual: "逐项确认",
  auto: "Auto",
  full_access: "Full Access",
  none: "关闭",
  off: "关闭",
  auto_effort: "自动",
  minimal: "最低",
  low: "低",
  medium: "中",
  high: "高",
  xhigh: "极高",
  max: "最高",
};
export function SessionControls({
  session,
  call,
}: {
  session: string;
  call: (patch: Record<string, unknown>) => Promise<{ controls?: Controls }>;
}) {
  const [value, set] = useState<Controls>(),
    [busy, wait] = useState(false),
    [error, fail] = useState("");
  const revision = useRef(0);
  useEffect(() => {
    let gone = false;
    set(undefined);
    wait(false);
    fail("");
    async function refresh() {
      const version = revision.current;
      try {
        const v = await call({});
        if (!gone && version === revision.current) set(v.controls);
      } catch {
        if (!gone) fail("会话设置暂不可用");
      }
    }
    void refresh();
    const timer = setInterval(() => {
      if (!document.hidden) void refresh();
    }, 10000);
    return () => {
      gone = true;
      revision.current++;
      clearInterval(timer);
    };
  }, [session, call]);

  async function save(patch: Record<string, unknown>) {
    const version = ++revision.current;
    wait(true);
    fail("");
    try {
      const result = await call(patch);
      if (version === revision.current) {
        if (!result.controls) throw new Error("未收到会话设置");
        set(result.controls);
      }
    } catch {
      if (version === revision.current) fail("保存失败，请重试");
    } finally {
      if (version === revision.current) wait(false);
    }
  }

  return (
    <div className="session-controls" aria-label="电脑会话设置">
      {value ? (
        <>
          <ChoicePopover
            kind="permission"
            key={session + ":permission"}
            ariaLabel="会话执行权限"
            value={value.permission}
            options={["inherit", "read-only", "manual", "auto", "full_access"]}
            disabled={busy}
            onChange={(permission) => void save({ permission })}
          />
          <ThinkingPicker
            key={session + ":effort"}
            ariaLabel="会话推理强度"
            value={value.effort}
            options={value.efforts}
            disabled={busy}
            onChange={(effort) => void save({ effort })}
          />
        </>
      ) : (
        <small>{error || "正在读取会话设置…"}</small>
      )}
      {value && error && <small role="alert">{error}</small>}
    </div>
  );
}
const describe: Record<string, string> = {
  inherit: "使用电脑当前的默认权限",
  "read-only": "只查看文件，不写入或执行命令",
  manual: "执行前逐项确认",
  auto: "由电脑自动判断需要的确认",
  full_access: "允许该会话完整执行任务",
};
function ChoicePopover({
  kind,
  ariaLabel,
  value,
  options,
  disabled,
  onChange,
}: {
  kind: "permission" | "effort";
  ariaLabel: string;
  value: string;
  options: string[];
  disabled?: boolean;
  onChange: (value: string) => void;
}) {
  const [open, setOpen] = useState(false);
  const [offset, setOffset] = useState(0);
  const element = useRef<HTMLDivElement>(null);
  useEffect(() => {
    if (!open) return;
    function close(event: PointerEvent) {
      if (!element.current?.contains(event.target as Node)) setOpen(false);
    }
    function key(event: KeyboardEvent) {
      if (event.key === "Escape") setOpen(false);
    }
    document.addEventListener("pointerdown", close);
    document.addEventListener("keydown", key);
    return () => {
      document.removeEventListener("pointerdown", close);
      document.removeEventListener("keydown", key);
    };
  }, [open]);
  const label =
    kind === "effort"
      ? value === "none" || value === "off"
        ? "off"
        : value === "on"
          ? "on"
          : value
      : names[value] || value;
  return (
    <div className="session-choice" ref={element}>
      <button
        type="button"
        className="session-choice-trigger"
        aria-label={ariaLabel}
        aria-haspopup="dialog"
        aria-expanded={open}
        disabled={disabled || !options.length}
        onClick={() => {
          const r = element.current?.getBoundingClientRect();
          if (r) {
            const width = Math.min(290, window.innerWidth - 40);
            const desired = kind === "effort" ? r.right - width : r.left;
            setOffset(
              Math.max(20, Math.min(window.innerWidth - 20 - width, desired)) -
                r.left,
            );
          }
          setOpen(!open);
        }}
      >
        {kind === "effort" ? (
          <svg viewBox="0 0 24 24" aria-hidden="true">
            <path d="M9 18h6m-5 3h4M8.5 14.5a6 6 0 1 1 7 0c-1 1-1.5 1.5-1.5 3h-4c0-1.5-.5-2-1.5-3Z" />
          </svg>
        ) : (
          <svg viewBox="0 0 24 24" aria-hidden="true">
            <path d="m12 3 8 3v6c0 5-8 9-8 9s-8-4-8-9V6Z" />
            <path d="m8 12 3 3 5-6" />
          </svg>
        )}
        <span>
          {kind === "effort" ? "thinking" : "权限"} ·{" "}
          {options.length ? label : "服务商默认"}
        </span>
        <svg viewBox="0 0 24 24" aria-hidden="true">
          <path d="m7 10 5 5 5-5" />
        </svg>
      </button>
      {open && (
        <div
          role="dialog"
          aria-label={kind === "effort" ? "推理强度" : "执行权限"}
          className={"session-choice-panel session-choice-panel--" + kind}
          style={{ left: offset, right: "auto" }}
        >
          <strong>
            {kind === "effort" ? "thinking intensity" : "执行权限"}
          </strong>
          <small>
            {kind === "effort"
              ? "available levels for the current model"
              : "仅用于当前电脑会话，下次任务生效"}
          </small>
          <div
            role="radiogroup"
            aria-label={kind === "effort" ? "推理档位" : "权限档位"}
            className={
              kind === "effort" ? "session-levels" : "session-permissions"
            }
          >
            {options.map((option) => (
              <button
                type="button"
                role="radio"
                aria-checked={option === value}
                key={option}
                disabled={disabled}
                className={option === value ? "is-active" : ""}
                onClick={() => {
                  onChange(option);
                  setOpen(false);
                }}
              >
                <span>
                  {kind === "effort"
                    ? option === "none" || option === "off"
                      ? "off"
                      : option
                    : names[option] || option}
                </span>
                {kind === "permission" && <small>{describe[option]}</small>}
              </button>
            ))}
          </div>
        </div>
      )}
    </div>
  );
}
export function ThinkingPicker(props: {
  ariaLabel: string;
  value: string;
  options: string[];
  disabled?: boolean;
  onChange: (value: string) => void;
}) {
  return <ChoicePopover {...props} kind="effort" />;
}
