import RawAnsi from "ansi-to-react";
import {
  Check,
  Copy,
  FolderSync,
  Play,
  Square,
  Terminal as TerminalIcon,
  Trash2,
} from "lucide-react";
import {
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ComponentType,
  type KeyboardEvent,
} from "react";
import type {
  AgentTerminalActivityEntry,
  WorkspaceTerminalShell,
  WorkspaceTerminalState,
} from "../../../../../shared/workspace-terminal";
import { useTranslation } from "../../../i18n";
import "./WorkspaceTerminalPanel.css";

const Ansi = RawAnsi as unknown as ComponentType<{ children?: string; linkify?: boolean }>;

type TerminalViewMode = "interactive" | "agent";

const SOURCE_LABELS: Record<AgentTerminalActivityEntry["source"], string> = {
  run_shell: "Shell",
  grep: "Grep",
  ast_grep: "AST-Grep",
  llatia_terminal: "LLATIA",
};

function formatDuration(startedAt: number, finishedAt?: number): string {
  const ms = Math.max(0, (finishedAt ?? Date.now()) - startedAt);
  if (ms < 1000) return `${ms}ms`;
  return `${(ms / 1000).toFixed(1)}s`;
}

export interface WorkspaceTerminalPanelProps {
  workspaceRoot?: string;
  active: boolean;
}

export function WorkspaceTerminalPanel({ workspaceRoot, active }: WorkspaceTerminalPanelProps) {
  const { t } = useTranslation();
  const [state, setState] = useState<WorkspaceTerminalState | null>(null);
  const [viewMode, setViewMode] = useState<TerminalViewMode>("interactive");
  const [commandInput, setCommandInput] = useState("");
  const [stdinInput, setStdinInput] = useState("");
  const [historyIndex, setHistoryIndex] = useState<number>(-1);
  const [copied, setCopied] = useState(false);
  const [error, setError] = useState<string>("");
  const scrollerRef = useRef<HTMLDivElement>(null);
  const inputRef = useRef<HTMLInputElement>(null);
  const pinnedToBottomRef = useRef(true);

  const api = window.workspaceTerminal;

  useEffect(() => {
    if (!api) return;
    let disposed = false;
    void api.getState().then((initial) => {
      if (!disposed) {
        setState(initial);
        setHistoryIndex(initial.commandHistory.length);
      }
    }).catch((err) => {
      if (!disposed) setError(err instanceof Error ? err.message : String(err));
    });

    const off = api.onEvent((event) => {
      if (disposed) return;
      if (event.type === "state") {
        setState(event.state);
        setHistoryIndex(event.state.commandHistory.length);
      } else if (event.type === "output") {
        setState((current) => {
          if (!current || current.terminalId !== event.terminalId) return current;
          return {
            ...current,
            output: current.output + event.chunk,
            truncated: current.truncated || Boolean(event.truncated),
          };
        });
      } else if (event.type === "agent_activity") {
        setState((current) => {
          if (!current) return current;
          const list = [...current.agentActivities];
          const index = list.findIndex((item) => item.id === event.entry.id);
          if (index >= 0) list[index] = event.entry;
          else list.push(event.entry);
          return { ...current, agentActivities: list.slice(-40) };
        });
      }
    });
    return () => {
      disposed = true;
      off();
    };
  }, [api]);

  // 工作区切换时自动同步建议目录（仅空闲且尚未执行过命令时生效）
  useEffect(() => {
    if (!api || !workspaceRoot) return;
    void api.setCwd(workspaceRoot, { onlyIfIdle: true }).catch(() => {});
  }, [api, workspaceRoot]);

  // 自动滚到底部（用户手动向上滚动查阅历史时不强行拉回）
  useEffect(() => {
    const scroller = scrollerRef.current;
    if (!scroller || !pinnedToBottomRef.current) return;
    scroller.scrollTop = scroller.scrollHeight;
  }, [state?.output, state?.agentActivities, viewMode]);

  useEffect(() => {
    if (active && viewMode === "interactive") {
      inputRef.current?.focus();
    }
  }, [active, viewMode]);

  const handleScroll = useCallback(() => {
    const scroller = scrollerRef.current;
    if (!scroller) return;
    const distance = scroller.scrollHeight - scroller.scrollTop - scroller.clientHeight;
    pinnedToBottomRef.current = distance < 36;
  }, []);

  const handleRunCommand = useCallback(async (overrideCommand?: string, overrideCwd?: string) => {
    if (!api) return;
    const cmd = (overrideCommand ?? commandInput).trim();
    if (!cmd) return;
    setError("");
    if (overrideCommand === undefined) setCommandInput("");
    pinnedToBottomRef.current = true;
    setViewMode("interactive");
    const result = await api.run(cmd, overrideCwd ? { cwd: overrideCwd } : undefined);
    if (!result.ok && result.error) {
      setError(result.error);
    }
  }, [api, commandInput]);

  const handleSendStdin = useCallback(async () => {
    if (!api || !stdinInput) return;
    setError("");
    const result = await api.writeInput(`${stdinInput}\n`);
    if (result.ok) {
      setStdinInput("");
    } else if (result.error) {
      setError(result.error);
    }
  }, [api, stdinInput]);

  const handleStop = useCallback(async () => {
    if (!api) return;
    await api.stop();
  }, [api]);

  const handleClear = useCallback(async () => {
    if (!api) return;
    setError("");
    if (viewMode === "interactive") {
      const next = await api.clear();
      setState(next);
    } else {
      const next = await api.clearAgentActivities();
      setState(next);
    }
  }, [api, viewMode]);

  const handleShellChange = useCallback(async (shell: WorkspaceTerminalShell) => {
    if (!api) return;
    setError("");
    const next = await api.setShell(shell);
    setState(next);
  }, [api]);

  const handleSyncWorkspaceCwd = useCallback(async () => {
    if (!api || !workspaceRoot) return;
    setError("");
    const next = await api.setCwd(workspaceRoot, { onlyIfIdle: false });
    setState(next);
  }, [api, workspaceRoot]);

  const handleCopy = useCallback(async () => {
    const text = viewMode === "interactive"
      ? (state?.output ?? "")
      : (state?.agentActivities ?? [])
        .map((entry) => `$ ${entry.command}\n${entry.output}`)
        .join("\n\n");
    if (!text) return;
    try {
      await navigator.clipboard.writeText(text);
      setCopied(true);
      window.setTimeout(() => setCopied(false), 1500);
    } catch {
      // ignore clipboard errors
    }
  }, [state, viewMode]);

  const handleInputKeyDown = useCallback((event: KeyboardEvent<HTMLInputElement>) => {
    if (event.key === "Enter") {
      event.preventDefault();
      if (state?.running) {
        void handleSendStdin();
      } else {
        void handleRunCommand();
      }
      return;
    }
    if (event.ctrlKey && event.key.toLowerCase() === "c") {
      if (state?.running) {
        event.preventDefault();
        void handleStop();
      }
      return;
    }
    if (event.ctrlKey && event.key.toLowerCase() === "l") {
      event.preventDefault();
      void handleClear();
      return;
    }
    const history = state?.commandHistory ?? [];
    if (!state?.running && event.key === "ArrowUp" && history.length > 0) {
      event.preventDefault();
      const nextIndex = historyIndex < 0 ? history.length - 1 : Math.max(0, historyIndex - 1);
      setHistoryIndex(nextIndex);
      setCommandInput(history[nextIndex] ?? "");
    } else if (!state?.running && event.key === "ArrowDown" && history.length > 0) {
      event.preventDefault();
      const nextIndex = Math.min(history.length, historyIndex + 1);
      setHistoryIndex(nextIndex);
      setCommandInput(nextIndex === history.length ? "" : (history[nextIndex] ?? ""));
    }
  }, [state, historyIndex, handleRunCommand, handleSendStdin, handleStop, handleClear]);

  const runningAgentCount = useMemo(
    () => (state?.agentActivities ?? []).filter((entry) => entry.status === "running").length,
    [state?.agentActivities],
  );

  if (!api) {
    return (
      <div className="cy-workspace-terminal cy-workspace-terminal--empty">
        <TerminalIcon size={24} />
        <p>{t("workspaceTerminal.unavailable")}</p>
      </div>
    );
  }

  return (
    <section className="cy-workspace-terminal" aria-label={t("workspaceTerminal.aria")}>
      <div className="cy-workspace-terminal__toolbar">
        <div className="cy-workspace-terminal__tabs" role="tablist" aria-label={t("workspaceTerminal.views")}>
          <button
            type="button"
            role="tab"
            aria-selected={viewMode === "interactive"}
            className={`cy-workspace-terminal__tab${viewMode === "interactive" ? " is-active" : ""}`}
            onClick={() => setViewMode("interactive")}
          >
            <TerminalIcon size={13} aria-hidden="true" />
            <span>{t("workspaceTerminal.interactive")}</span>
            {state?.running && <span className="cy-workspace-terminal__dot is-running" aria-label={t("workspaceTerminal.running")} />}
          </button>
          <button
            type="button"
            role="tab"
            aria-selected={viewMode === "agent"}
            className={`cy-workspace-terminal__tab${viewMode === "agent" ? " is-active" : ""}`}
            onClick={() => setViewMode("agent")}
          >
            <span>{t("workspaceTerminal.agentStream")}</span>
            {(state?.agentActivities.length ?? 0) > 0 && (
              <span className={`cy-workspace-terminal__badge${runningAgentCount > 0 ? " is-running" : ""}`}>
                {runningAgentCount > 0 ? t("workspaceTerminal.runningCount", { count: runningAgentCount }) : state?.agentActivities.length}
              </span>
            )}
          </button>
        </div>

        <div className="cy-workspace-terminal__actions">
          {viewMode === "interactive" && (state?.availableShells.length ?? 0) > 1 && (
            <select
              className="cy-workspace-terminal__shell-select"
              aria-label={t("workspaceTerminal.chooseShell")}
              value={state?.shell ?? "powershell"}
              disabled={Boolean(state?.running)}
              onChange={(event) => void handleShellChange(event.target.value as WorkspaceTerminalShell)}
            >
              {state?.availableShells.map((option) => (
                <option key={option.id} value={option.id}>
                  {option.label}
                </option>
              ))}
            </select>
          )}
          {workspaceRoot && !state?.running && viewMode === "interactive" && (
            <button
              type="button"
              className="cy-workspace-terminal__icon-btn"
              title={t("workspaceTerminal.syncCwd", { path: workspaceRoot })}
              aria-label={t("workspaceTerminal.syncCwdAria")}
              onClick={() => void handleSyncWorkspaceCwd()}
            >
              <FolderSync size={14} />
            </button>
          )}
          {state?.running && viewMode === "interactive" && (
            <button
              type="button"
              className="cy-workspace-terminal__stop-btn"
              title={t("workspaceTerminal.stopTitle")}
              onClick={() => void handleStop()}
            >
              <Square size={12} />
              <span>{t("workspaceTerminal.stop")}</span>
            </button>
          )}
          <button
            type="button"
            className="cy-workspace-terminal__icon-btn"
            title={t("workspaceTerminal.copy")}
            aria-label={t("workspaceTerminal.copy")}
            onClick={() => void handleCopy()}
          >
            {copied ? <Check size={14} /> : <Copy size={14} />}
          </button>
          <button
            type="button"
            className="cy-workspace-terminal__icon-btn"
            title={t("workspaceTerminal.clear")}
            aria-label={t("workspaceTerminal.clear")}
            onClick={() => void handleClear()}
          >
            <Trash2 size={14} />
          </button>
        </div>
      </div>

      <div className="cy-workspace-terminal__status-bar">
        <span className="cy-workspace-terminal__status-chip">
          LOCAL · {state?.shellShortLabel ?? "SHELL"}
        </span>
        <span className="cy-workspace-terminal__cwd" title={state?.cwd}>
          {state?.cwd ?? ""}
        </span>
        <span className={`cy-workspace-terminal__status-text${state?.running ? " is-running" : ""}`}>
          {state?.statusText ?? t("workspaceTerminal.ready")}
        </span>
      </div>

      {error && (
        <div className="cy-workspace-terminal__error" role="alert">
          {error}
        </div>
      )}

      <div
        ref={scrollerRef}
        className="cy-workspace-terminal__body"
        onScroll={handleScroll}
        onClick={() => {
          if (viewMode === "interactive" && !window.getSelection()?.toString()) {
            inputRef.current?.focus();
          }
        }}
      >
        {viewMode === "interactive" ? (
          <>
            {state?.output ? (
              <pre className="cy-workspace-terminal__output">
                <Ansi>{state.output}</Ansi>
              </pre>
            ) : (
              <div className="cy-workspace-terminal__welcome">
                {t("workspaceTerminal.welcome")}
              </div>
            )}

            {/* LLATIA 原生风格内联提示符行：紧随输出流底部滚动 */}
            <div className="cy-workspace-terminal__prompt-block">
              <div className="cy-workspace-terminal__prompt-meta">
                <span className="is-identity">{state?.identity ?? "local"}</span>
                <span className="is-shell">{state?.shellShortLabel ?? "PWSH"}</span>
                <span className="is-dir">{state?.cwd ?? ""}</span>
              </div>
              <div className="cy-workspace-terminal__prompt-input-row">
                <span className="cy-workspace-terminal__prompt-sigil" aria-hidden="true">
                  {state?.running ? ">" : "$"}
                </span>
                <input
                  ref={inputRef}
                  type="text"
                  className="cy-workspace-terminal__input"
                  aria-label={state?.running ? t("workspaceTerminal.stdinAria") : t("workspaceTerminal.commandAria")}
                  placeholder={state?.running ? t("workspaceTerminal.stdinPlaceholder") : t("workspaceTerminal.commandPlaceholder")}
                  value={state?.running ? stdinInput : commandInput}
                  onChange={(event) => (state?.running ? setStdinInput(event.target.value) : setCommandInput(event.target.value))}
                  onKeyDown={handleInputKeyDown}
                  spellCheck={false}
                  autoComplete="off"
                />
                {!state?.running && commandInput.trim() && (
                  <button
                    type="button"
                    className="cy-workspace-terminal__run-btn"
                    title={t("workspaceTerminal.run")}
                    onClick={() => void handleRunCommand()}
                  >
                    <Play size={12} />
                  </button>
                )}
              </div>
            </div>
          </>
        ) : (
          <div className="cy-workspace-terminal__agent-list">
            {(state?.agentActivities.length ?? 0) === 0 ? (
              <div className="cy-workspace-terminal__welcome">
                {t("workspaceTerminal.agentEmpty")}
              </div>
            ) : (
              [...(state?.agentActivities ?? [])].reverse().map((entry) => (
                <article key={entry.id} className={`cy-workspace-terminal__activity is-${entry.status}`}>
                  <header className="cy-workspace-terminal__activity-head">
                    <span className="cy-workspace-terminal__activity-source">{SOURCE_LABELS[entry.source]}</span>
                    <code className="cy-workspace-terminal__activity-cmd" title={entry.command}>{entry.command}</code>
                    <span className={`cy-workspace-terminal__activity-status is-${entry.status}`}>
                      {entry.status === "running"
                        ? t("workspaceTerminal.statusRunning")
                        : entry.status === "success"
                          ? t("workspaceTerminal.statusSuccess", { duration: formatDuration(entry.startedAt, entry.finishedAt) })
                          : entry.status === "cancelled"
                            ? t("workspaceTerminal.statusCancelled")
                            : t("workspaceTerminal.statusFailed", { code: typeof entry.exitCode === "number" ? ` (${entry.exitCode})` : "" })}
                    </span>
                    {(entry.source === "run_shell" || entry.source === "llatia_terminal") && !state?.running && (
                      <button
                        type="button"
                        className="cy-workspace-terminal__rerun-btn"
                        title={t("workspaceTerminal.rerunTitle")}
                        onClick={() => void handleRunCommand(entry.command, entry.cwd)}
                      >
                        <Play size={11} />
                        <span>{t("workspaceTerminal.rerun")}</span>
                      </button>
                    )}
                  </header>
                  {entry.output && (
                    <pre className="cy-workspace-terminal__activity-out">
                      <Ansi>{entry.output}</Ansi>
                    </pre>
                  )}
                </article>
              ))
            )}
          </div>
        )}
      </div>
    </section>
  );
}
