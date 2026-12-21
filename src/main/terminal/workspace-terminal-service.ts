import { spawn, type ChildProcessWithoutNullStreams } from "node:child_process";
import * as fs from "node:fs";
import * as os from "node:os";
import * as path from "node:path";
import type {
  AgentTerminalActivityEntry,
  WorkspaceTerminalEvent,
  WorkspaceTerminalRunResult,
  WorkspaceTerminalShell,
  WorkspaceTerminalShellOption,
  WorkspaceTerminalState,
} from "../../shared/workspace-terminal";
import { resolveShellExecutable } from "../orchestrator/shell-runtime";
import { killTree } from "../orchestrator/tools/builtin-tools/shell-job-manager";

const DEFAULT_TERMINAL_ID = "workspace-terminal-default";
const MAX_OUTPUT_CHARS = 250_000;
const MAX_ACTIVITY_OUTPUT_CHARS = 48_000;
const MAX_AGENT_ACTIVITIES = 40;
const MAX_HISTORY_ENTRIES = 100;
const DEFAULT_TIMEOUT_MS = 10 * 60_000;
const CWD_SENTINEL = "__LATIA_TERM_CWD__";

const utf8StrictDecoder = new TextDecoder("utf-8", { fatal: true });
let gbkDecoder: TextDecoder | null = null;
try {
  gbkDecoder = new TextDecoder("gbk");
} catch {
  gbkDecoder = null;
}

function decodeChunk(chunk: Buffer): string {
  try {
    return utf8StrictDecoder.decode(chunk);
  } catch {
    if (gbkDecoder) {
      try {
        return gbkDecoder.decode(chunk);
      } catch {
        // fall through
      }
    }
    return chunk.toString("utf8");
  }
}

function firstExisting(candidates: Array<string | undefined>): string | null {
  for (const candidate of candidates) {
    if (!candidate) continue;
    try {
      if (fs.existsSync(candidate) && fs.statSync(candidate).isFile()) {
        return candidate;
      }
    } catch {
      // ignore inaccessible paths
    }
  }
  return null;
}

function findInPath(executable: string): string | null {
  const pathEnv = process.env.PATH || process.env.Path || "";
  const dirs = pathEnv.split(path.delimiter).filter(Boolean);
  for (const dir of dirs) {
    const full = path.join(dir, executable);
    try {
      if (fs.existsSync(full) && fs.statSync(full).isFile()) return full;
    } catch {
      // ignore
    }
  }
  return null;
}

async function probeLocalShells(): Promise<WorkspaceTerminalShellOption[]> {
  const options: WorkspaceTerminalShellOption[] = [];
  if (process.platform === "win32") {
    const pwsh = findInPath("pwsh.exe")
      ?? firstExisting([
        path.join(process.env.ProgramFiles || "C:\\Program Files", "PowerShell", "7", "pwsh.exe"),
      ]);
    if (pwsh) {
      options.push({ id: "pwsh", label: "PowerShell 7", shortLabel: "PWSH", executable: pwsh });
    }
    const sysRoot = process.env.SystemRoot || "C:\\Windows";
    const winPs = firstExisting([
      path.join(sysRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe"),
    ]) ?? findInPath("powershell.exe");
    if (winPs) {
      options.push({ id: "powershell", label: "Windows PowerShell", shortLabel: "PS", executable: winPs });
    }
    const bash = await resolveShellExecutable("bash");
    if (bash?.executable) {
      options.push({ id: "bash", label: "Git Bash", shortLabel: "BASH", executable: bash.executable });
    }
    const cmdExe = process.env.ComSpec || path.join(sysRoot, "System32", "cmd.exe");
    if (fs.existsSync(cmdExe)) {
      options.push({ id: "cmd", label: "Command Prompt", shortLabel: "CMD", executable: cmdExe });
    }
  } else {
    const bash = await resolveShellExecutable("bash");
    if (bash?.executable) {
      options.push({ id: "bash", label: "Bash", shortLabel: "BASH", executable: bash.executable });
    }
    const pwsh = findInPath("pwsh");
    if (pwsh) {
      options.push({ id: "pwsh", label: "PowerShell", shortLabel: "PWSH", executable: pwsh });
    }
  }
  return options;
}

function buildShellInvocation(
  shell: WorkspaceTerminalShellOption,
  command: string,
): { executable: string; args: string[]; windowsVerbatimArguments?: boolean } {
  if (shell.id === "pwsh" || shell.id === "powershell") {
    // Capture updated working directory via sentinel after user command completes
    const wrapped =
      `[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false); ` +
      `$OutputEncoding = [System.Text.UTF8Encoding]::new($false); ` +
      `& { ${command}\n }; ` +
      `$__latia_ec = if ($LASTEXITCODE -ne $null) { $LASTEXITCODE } elseif ($?) { 0 } else { 1 }; ` +
      `Write-Output ""; Write-Output "${CWD_SENTINEL}$((Get-Location).Path)"; exit $__latia_ec`;
    return {
      executable: shell.executable,
      args: ["-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", wrapped],
    };
  }
  if (shell.id === "bash") {
    const wrapped =
      `${command}\n__latia_ec=$?\nprintf "\\n${CWD_SENTINEL}%s\\n" "$(pwd -W 2>/dev/null || pwd)"\nexit $__latia_ec`;
    return {
      executable: shell.executable,
      args: ["-lc", wrapped],
    };
  }
  // cmd
  const wrapped = `${command} & set "__latia_ec=%ERRORLEVEL%" & echo. & echo ${CWD_SENTINEL}%CD% & exit /b %__latia_ec%`;
  return {
    executable: shell.executable,
    args: ["/d", "/s", "/c", `"${wrapped}"`],
    windowsVerbatimArguments: process.platform === "win32",
  };
}

function resolveInitialCwd(candidate?: string): string {
  if (candidate && candidate.trim()) {
    try {
      const full = path.resolve(candidate.trim());
      if (fs.existsSync(full) && fs.statSync(full).isDirectory()) return full;
    } catch {
      // fallback
    }
  }
  const cwd = process.cwd();
  if (fs.existsSync(cwd)) return cwd;
  return os.homedir();
}

interface TerminalSession {
  terminalId: string;
  cwd: string;
  shell: WorkspaceTerminalShell;
  running: boolean;
  hasExecuted: boolean;
  statusText: string;
  output: string;
  truncated: boolean;
  commandHistory: string[];
  activeChild: ChildProcessWithoutNullStreams | null;
  cancelled: boolean;
}

class WorkspaceTerminalService {
  private readonly sessions = new Map<string, TerminalSession>();
  private readonly listeners = new Set<(event: WorkspaceTerminalEvent) => void>();
  private readonly openForControlListeners = new Set<() => void>();
  private readonly agentActivities: AgentTerminalActivityEntry[] = [];
  private availableShells: WorkspaceTerminalShellOption[] | null = null;
  private probingPromise: Promise<WorkspaceTerminalShellOption[]> | null = null;
  private readonly identity = `${os.userInfo().username}@${os.hostname()}`;

  private async ensureShells(): Promise<WorkspaceTerminalShellOption[]> {
    if (this.availableShells) return this.availableShells;
    this.probingPromise ??= probeLocalShells().then((shells) => {
      this.availableShells = shells;
      return shells;
    });
    return this.probingPromise;
  }

  private async getOrCreateSession(terminalId = DEFAULT_TERMINAL_ID): Promise<TerminalSession> {
    const existing = this.sessions.get(terminalId);
    if (existing) return existing;
    const shells = await this.ensureShells();
    const defaultShell = shells[0]?.id ?? (process.platform === "win32" ? "powershell" : "bash");
    const defaultLabel = shells[0]?.label ?? defaultShell.toUpperCase();
    const session: TerminalSession = {
      terminalId,
      cwd: resolveInitialCwd(),
      shell: defaultShell,
      running: false,
      hasExecuted: false,
      statusText: `LOCAL · ${defaultLabel}`,
      output: "",
      truncated: false,
      commandHistory: [],
      activeChild: null,
      cancelled: false,
    };
    this.sessions.set(terminalId, session);
    return session;
  }

  private resolveShellOption(session: TerminalSession, shells: WorkspaceTerminalShellOption[]): WorkspaceTerminalShellOption {
    return shells.find((item) => item.id === session.shell)
      ?? shells[0]
      ?? {
        id: "cmd",
        label: "Command Prompt",
        shortLabel: "CMD",
        executable: process.env.ComSpec || "cmd.exe",
      };
  }

  private toState(session: TerminalSession, shells: WorkspaceTerminalShellOption[]): WorkspaceTerminalState {
    const shellOption = this.resolveShellOption(session, shells);
    return {
      terminalId: session.terminalId,
      running: session.running,
      cwd: session.cwd,
      shell: shellOption.id,
      shellLabel: shellOption.label,
      shellShortLabel: shellOption.shortLabel,
      availableShells: shells,
      identity: this.identity,
      statusText: session.statusText,
      output: session.output,
      truncated: session.truncated,
      commandHistory: [...session.commandHistory],
      agentActivities: this.agentActivities.map((entry) => ({ ...entry })),
    };
  }

  private emit(event: WorkspaceTerminalEvent): void {
    for (const listener of this.listeners) {
      try {
        listener(event);
      } catch {
        // isolate subscriber errors
      }
    }
  }

  private appendOutput(session: TerminalSession, chunk: string): void {
    if (!chunk) return;
    session.output += chunk;
    if (session.output.length > MAX_OUTPUT_CHARS) {
      const overflow = session.output.length - MAX_OUTPUT_CHARS;
      const boundary = session.output.indexOf("\n", overflow);
      session.output = "[… 较早的终端输出已省略 …]\n" + session.output.slice(boundary >= 0 ? boundary + 1 : overflow);
      session.truncated = true;
    }
    this.emit({ type: "output", terminalId: session.terminalId, chunk, truncated: session.truncated });
  }

  onEvent(listener: (event: WorkspaceTerminalEvent) => void): () => void {
    this.listeners.add(listener);
    return () => { this.listeners.delete(listener); };
  }

  onOpenForControl(listener: () => void): () => void {
    this.openForControlListeners.add(listener);
    return () => { this.openForControlListeners.delete(listener); };
  }

  requestOpenForControl(): void {
    for (const listener of this.openForControlListeners) {
      try {
        listener();
      } catch {
        // ignore
      }
    }
  }

  async getState(terminalId = DEFAULT_TERMINAL_ID): Promise<WorkspaceTerminalState> {
    const shells = await this.ensureShells();
    const session = await this.getOrCreateSession(terminalId);
    return this.toState(session, shells);
  }

  async setShell(shell: WorkspaceTerminalShell, terminalId = DEFAULT_TERMINAL_ID): Promise<WorkspaceTerminalState> {
    const shells = await this.ensureShells();
    const session = await this.getOrCreateSession(terminalId);
    const match = shells.find((item) => item.id === shell);
    if (match && !session.running) {
      session.shell = match.id;
      session.statusText = `LOCAL · ${match.label}`;
    }
    const state = this.toState(session, shells);
    this.emit({ type: "state", terminalId: session.terminalId, state });
    return state;
  }

  async setCwd(
    cwd: string,
    options: { terminalId?: string; onlyIfIdle?: boolean } = {},
  ): Promise<WorkspaceTerminalState> {
    const shells = await this.ensureShells();
    const session = await this.getOrCreateSession(options.terminalId);
    const canApply = !session.running && (!options.onlyIfIdle || !session.hasExecuted);
    if (canApply && cwd && cwd.trim()) {
      try {
        const full = path.resolve(cwd.trim());
        if (fs.existsSync(full) && fs.statSync(full).isDirectory()) {
          session.cwd = full;
        }
      } catch {
        // ignore invalid cwd
      }
    }
    const state = this.toState(session, shells);
    this.emit({ type: "state", terminalId: session.terminalId, state });
    return state;
  }

  async clear(terminalId = DEFAULT_TERMINAL_ID): Promise<WorkspaceTerminalState> {
    const shells = await this.ensureShells();
    const session = await this.getOrCreateSession(terminalId);
    const shellOption = this.resolveShellOption(session, shells);
    session.output = "";
    session.truncated = false;
    if (!session.running) session.statusText = `LOCAL · ${shellOption.label}`;
    const state = this.toState(session, shells);
    this.emit({ type: "state", terminalId: session.terminalId, state });
    return state;
  }

  async clearAgentActivities(terminalId = DEFAULT_TERMINAL_ID): Promise<WorkspaceTerminalState> {
    const shells = await this.ensureShells();
    const session = await this.getOrCreateSession(terminalId);
    // Keep any currently running activities, clear finished ones
    for (let index = this.agentActivities.length - 1; index >= 0; index -= 1) {
      if (this.agentActivities[index]?.status !== "running") {
        this.agentActivities.splice(index, 1);
      }
    }
    const state = this.toState(session, shells);
    this.emit({ type: "state", terminalId: session.terminalId, state });
    return state;
  }

  async writeInput(text: string, terminalId = DEFAULT_TERMINAL_ID): Promise<{ ok: boolean; error?: string }> {
    const session = await this.getOrCreateSession(terminalId);
    if (!session.running || !session.activeChild || session.activeChild.stdin.destroyed) {
      return { ok: false, error: "当前没有正在运行的可交互命令。" };
    }
    try {
      session.activeChild.stdin.write(text);
      return { ok: true };
    } catch (error) {
      return { ok: false, error: error instanceof Error ? error.message : String(error) };
    }
  }

  async stop(terminalId = DEFAULT_TERMINAL_ID): Promise<{ ok: boolean }> {
    const session = await this.getOrCreateSession(terminalId);
    if (!session.running || !session.activeChild) return { ok: true };
    session.cancelled = true;
    try {
      await killTree(session.activeChild);
    } catch {
      try {
        session.activeChild.kill();
      } catch {
        // ignore
      }
    }
    return { ok: true };
  }

  async run(
    rawCommand: string,
    options: { terminalId?: string; cwd?: string } = {},
  ): Promise<WorkspaceTerminalRunResult> {
    const command = rawCommand.trim();
    if (!command) return { ok: false, error: "命令不能为空。" };
    const shells = await this.ensureShells();
    const session = await this.getOrCreateSession(options.terminalId);
    if (session.running) {
      return { ok: false, error: "终端正在执行命令，请等待结束或先停止当前命令。" };
    }
    if (options.cwd && options.cwd.trim()) {
      try {
        const resolved = path.resolve(options.cwd.trim());
        if (fs.existsSync(resolved) && fs.statSync(resolved).isDirectory()) {
          session.cwd = resolved;
        }
      } catch {
        // keep current cwd
      }
    }

    const shellOption = this.resolveShellOption(session, shells);
    if (session.commandHistory.at(-1) !== command) {
      session.commandHistory.push(command);
      if (session.commandHistory.length > MAX_HISTORY_ENTRIES) {
        session.commandHistory.shift();
      }
    }
    session.hasExecuted = true;
    session.running = true;
    session.cancelled = false;
    session.statusText = "运行中…";

    // Echo themed prompt header matching original LLATIA WorkspaceTerminalPaneViewModel
    this.appendOutput(
      session,
      `\u001b[32m${this.identity}\u001b[0m  \u001b[35m${shellOption.shortLabel}\u001b[0m  \u001b[33m${session.cwd}\u001b[0m\n$ ${command}\n`,
    );
    this.emit({ type: "state", terminalId: session.terminalId, state: this.toState(session, shells) });

    const invocation = buildShellInvocation(shellOption, command);
    return new Promise<WorkspaceTerminalRunResult>((resolve) => {
      let child: ChildProcessWithoutNullStreams;
      try {
        child = spawn(invocation.executable, invocation.args, {
          cwd: session.cwd,
          env: {
            ...process.env,
            FORCE_COLOR: "1",
            TERM: "xterm-256color",
          },
          shell: false,
          windowsHide: true,
          windowsVerbatimArguments: invocation.windowsVerbatimArguments,
        });
      } catch (error) {
        session.running = false;
        const message = error instanceof Error ? error.message : String(error);
        session.statusText = `启动失败：${message}`;
        this.appendOutput(session, `[${session.statusText}]\n`);
        this.emit({ type: "state", terminalId: session.terminalId, state: this.toState(session, shells) });
        resolve({ ok: false, error: message, cwd: session.cwd });
        return;
      }

      session.activeChild = child;
      let timedOut = false;
      let settled = false;
      let pendingTail = "";

      const flushChunk = (text: string) => {
        if (!text) return;
        const combined = pendingTail + text;
        const sentinelIndex = combined.indexOf(CWD_SENTINEL);
        if (sentinelIndex >= 0) {
          const before = combined.slice(0, sentinelIndex);
          if (before) this.appendOutput(session, before);
          pendingTail = combined.slice(sentinelIndex);
          const newlineIndex = pendingTail.indexOf("\n");
          if (newlineIndex >= 0) {
            const rawCwd = pendingTail.slice(CWD_SENTINEL.length, newlineIndex).trim();
            if (rawCwd) {
              try {
                const resolved = path.resolve(rawCwd);
                if (fs.existsSync(resolved) && fs.statSync(resolved).isDirectory()) {
                  session.cwd = resolved;
                }
              } catch {
                // ignore invalid sentinel path
              }
            }
            const after = pendingTail.slice(newlineIndex + 1);
            pendingTail = "";
            if (after) this.appendOutput(session, after);
          }
          return;
        }
        // Keep a tiny suffix in case CWD_SENTINEL splits across two TCP/pipe chunks
        const hold = Math.min(CWD_SENTINEL.length - 1, combined.length);
        const emitPart = combined.slice(0, combined.length - hold);
        pendingTail = combined.slice(combined.length - hold);
        if (emitPart) this.appendOutput(session, emitPart);
      };

      const timeoutTimer = setTimeout(() => {
        timedOut = true;
        try {
          killTree(child);
        } catch {
          try { child.kill(); } catch { /* ignore */ }
        }
      }, DEFAULT_TIMEOUT_MS);

      child.stdout.on("data", (buf: Buffer) => {
        flushChunk(decodeChunk(buf));
      });
      child.stderr.on("data", (buf: Buffer) => {
        this.appendOutput(session, decodeChunk(buf));
      });

      const finish = (exitCode: number | null, errMessage?: string) => {
        if (settled) return;
        settled = true;
        clearTimeout(timeoutTimer);
        if (pendingTail) {
          const idx = pendingTail.indexOf(CWD_SENTINEL);
          if (idx >= 0) {
            const before = pendingTail.slice(0, idx);
            if (before) this.appendOutput(session, before);
            const rawCwd = pendingTail.slice(idx + CWD_SENTINEL.length).trim();
            if (rawCwd) {
              try {
                const resolved = path.resolve(rawCwd);
                if (fs.existsSync(resolved) && fs.statSync(resolved).isDirectory()) {
                  session.cwd = resolved;
                }
              } catch {
                // ignore
              }
            }
          } else {
            this.appendOutput(session, pendingTail);
          }
          pendingTail = "";
        }

        session.activeChild = null;
        session.running = false;
        const cancelled = session.cancelled;
        session.cancelled = false;
        if (errMessage) {
          session.statusText = `执行异常：${errMessage}`;
        } else if (cancelled) {
          session.statusText = "已停止";
        } else if (timedOut) {
          session.statusText = "执行超时（10 分钟）";
        } else {
          session.statusText = `已退出（code ${exitCode ?? 0}）`;
        }
        this.appendOutput(session, `[${session.statusText}]\n`);
        this.emit({ type: "state", terminalId: session.terminalId, state: this.toState(session, shells) });
        resolve({
          ok: !errMessage && !timedOut && !cancelled && (exitCode ?? 0) === 0,
          exitCode,
          cwd: session.cwd,
          timedOut,
          cancelled,
          ...(errMessage ? { error: errMessage } : {}),
        });
      };

      child.once("error", (error) => finish(-1, error.message));
      child.once("close", (code) => finish(code));
    });
  }

  recordAgentCommandStart(input: {
    id: string;
    source: AgentTerminalActivityEntry["source"];
    command: string;
    cwd?: string;
  }): void {
    const entry: AgentTerminalActivityEntry = {
      id: input.id,
      source: input.source,
      command: input.command,
      cwd: input.cwd,
      status: "running",
      startedAt: Date.now(),
      output: "",
    };
    const existingIdx = this.agentActivities.findIndex((item) => item.id === input.id);
    if (existingIdx >= 0) this.agentActivities[existingIdx] = entry;
    else {
      this.agentActivities.push(entry);
      while (this.agentActivities.length > MAX_AGENT_ACTIVITIES) {
        this.agentActivities.shift();
      }
    }
    this.emit({ type: "agent_activity", entry: { ...entry } });
  }

  recordAgentCommandOutput(id: string, chunk: string): void {
    if (!chunk) return;
    const entry = this.agentActivities.find((item) => item.id === id);
    if (!entry) return;
    entry.output += chunk;
    if (entry.output.length > MAX_ACTIVITY_OUTPUT_CHARS) {
      entry.output = "[… 输出已截断 …]\n" + entry.output.slice(-MAX_ACTIVITY_OUTPUT_CHARS);
      entry.truncated = true;
    }
    this.emit({ type: "agent_activity", entry: { ...entry } });
  }

  recordAgentCommandFinish(
    id: string,
    result: { status: "success" | "error" | "cancelled"; exitCode?: number | null; summary?: string },
  ): void {
    const entry = this.agentActivities.find((item) => item.id === id);
    if (!entry) return;
    entry.status = result.status;
    entry.exitCode = result.exitCode;
    entry.finishedAt = Date.now();
    if (result.summary && !entry.output.trim()) {
      entry.output = result.summary.slice(0, MAX_ACTIVITY_OUTPUT_CHARS);
    }
    this.emit({ type: "agent_activity", entry: { ...entry } });
  }

  async disposeAll(): Promise<void> {
    for (const session of this.sessions.values()) {
      if (session.activeChild) {
        session.cancelled = true;
        try {
          killTree(session.activeChild);
        } catch {
          try { session.activeChild.kill(); } catch { /* ignore */ }
        }
        session.activeChild = null;
        session.running = false;
      }
    }
  }
}

export const workspaceTerminalService = new WorkspaceTerminalService();
