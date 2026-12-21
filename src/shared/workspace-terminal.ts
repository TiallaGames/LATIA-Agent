export type WorkspaceTerminalShell = "pwsh" | "powershell" | "bash" | "cmd";

export interface WorkspaceTerminalShellOption {
  id: WorkspaceTerminalShell;
  label: string;
  shortLabel: string;
  executable: string;
}

export interface AgentTerminalActivityEntry {
  id: string;
  source: "run_shell" | "grep" | "ast_grep" | "llatia_terminal";
  command: string;
  cwd?: string;
  status: "running" | "success" | "error" | "cancelled";
  startedAt: number;
  finishedAt?: number;
  exitCode?: number | null;
  output: string;
  truncated?: boolean;
}

export interface WorkspaceTerminalState {
  terminalId: string;
  running: boolean;
  cwd: string;
  shell: WorkspaceTerminalShell;
  shellLabel: string;
  shellShortLabel: string;
  availableShells: WorkspaceTerminalShellOption[];
  identity: string;
  statusText: string;
  output: string;
  truncated: boolean;
  commandHistory: string[];
  agentActivities: AgentTerminalActivityEntry[];
}

export type WorkspaceTerminalEvent =
  | { type: "output"; terminalId: string; chunk: string; truncated?: boolean }
  | { type: "state"; terminalId: string; state: WorkspaceTerminalState }
  | { type: "agent_activity"; entry: AgentTerminalActivityEntry };

export interface WorkspaceTerminalRunResult {
  ok: boolean;
  exitCode?: number | null;
  cwd?: string;
  timedOut?: boolean;
  cancelled?: boolean;
  error?: string;
}

export interface WorkspaceTerminalApi {
  getState(terminalId?: string): Promise<WorkspaceTerminalState>;
  run(command: string, options?: { terminalId?: string; cwd?: string }): Promise<WorkspaceTerminalRunResult>;
  writeInput(text: string, terminalId?: string): Promise<{ ok: boolean; error?: string }>;
  stop(terminalId?: string): Promise<{ ok: boolean }>;
  clear(terminalId?: string): Promise<WorkspaceTerminalState>;
  clearAgentActivities(): Promise<WorkspaceTerminalState>;
  setShell(shell: WorkspaceTerminalShell, terminalId?: string): Promise<WorkspaceTerminalState>;
  setCwd(cwd: string, options?: { terminalId?: string; onlyIfIdle?: boolean }): Promise<WorkspaceTerminalState>;
  onEvent(callback: (event: WorkspaceTerminalEvent) => void): () => void;
  onOpenForControl(callback: () => void): () => void;
}
