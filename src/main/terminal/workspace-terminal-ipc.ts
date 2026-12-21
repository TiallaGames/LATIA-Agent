import { BrowserWindow } from "electron";
import type { IpcScope } from "../application/ipc-scope";
import type { WorkspaceTerminalShell } from "../../shared/workspace-terminal";
import { reactChatWindow } from "../windows/window-state";
import { workspaceTerminalService } from "./workspace-terminal-service";

const VALID_SHELLS = new Set<WorkspaceTerminalShell>(["pwsh", "powershell", "bash", "cmd"]);

export function registerWorkspaceTerminalIpc(ipc: IpcScope): () => void {
  function trusted(event: Electron.IpcMainInvokeEvent): void {
    const win = BrowserWindow.fromWebContents(event.sender);
    const url = event.senderFrame?.url ?? "";
    if (
      !win
      || (reactChatWindow && win !== reactChatWindow)
      || event.senderFrame !== event.sender.mainFrame
      || !(url.startsWith("file:") || /^http:\/\/localhost:\d+\//.test(url))
    ) {
      throw new Error("Untrusted workspace terminal caller.");
    }
  }

  const offEvent = workspaceTerminalService.onEvent((payload) => {
    if (reactChatWindow && !reactChatWindow.isDestroyed()) {
      reactChatWindow.webContents.send("workspace-terminal:event", payload);
    }
  });

  const offOpen = workspaceTerminalService.onOpenForControl(() => {
    if (reactChatWindow && !reactChatWindow.isDestroyed()) {
      reactChatWindow.webContents.send("workspace-terminal:open-for-control");
    }
  });

  ipc.handle("workspace-terminal:get-state", (event, terminalId?: string) => {
    trusted(event);
    return workspaceTerminalService.getState(typeof terminalId === "string" ? terminalId : undefined);
  });

  ipc.handle(
    "workspace-terminal:run",
    (event, payload: { command?: unknown; terminalId?: unknown; cwd?: unknown }) => {
      trusted(event);
      if (typeof payload?.command !== "string" || !payload.command.trim()) {
        return { ok: false, error: "命令不能为空。" };
      }
      return workspaceTerminalService.run(payload.command, {
        terminalId: typeof payload.terminalId === "string" ? payload.terminalId : undefined,
        cwd: typeof payload.cwd === "string" ? payload.cwd : undefined,
      });
    },
  );

  ipc.handle(
    "workspace-terminal:write-input",
    (event, payload: { text?: unknown; terminalId?: unknown }) => {
      trusted(event);
      if (typeof payload?.text !== "string") return { ok: false, error: "输入无效。" };
      return workspaceTerminalService.writeInput(
        payload.text,
        typeof payload.terminalId === "string" ? payload.terminalId : undefined,
      );
    },
  );

  ipc.handle("workspace-terminal:stop", (event, terminalId?: string) => {
    trusted(event);
    return workspaceTerminalService.stop(typeof terminalId === "string" ? terminalId : undefined);
  });

  ipc.handle("workspace-terminal:clear", (event, terminalId?: string) => {
    trusted(event);
    return workspaceTerminalService.clear(typeof terminalId === "string" ? terminalId : undefined);
  });

  ipc.handle("workspace-terminal:clear-agent-activities", (event, terminalId?: string) => {
    trusted(event);
    return workspaceTerminalService.clearAgentActivities(typeof terminalId === "string" ? terminalId : undefined);
  });

  ipc.handle(
    "workspace-terminal:set-shell",
    (event, payload: { shell?: unknown; terminalId?: unknown }) => {
      trusted(event);
      if (typeof payload?.shell !== "string" || !VALID_SHELLS.has(payload.shell as WorkspaceTerminalShell)) {
        throw new Error("Unsupported shell.");
      }
      return workspaceTerminalService.setShell(
        payload.shell as WorkspaceTerminalShell,
        typeof payload.terminalId === "string" ? payload.terminalId : undefined,
      );
    },
  );

  ipc.handle(
    "workspace-terminal:set-cwd",
    (event, payload: { cwd?: unknown; terminalId?: unknown; onlyIfIdle?: unknown }) => {
      trusted(event);
      if (typeof payload?.cwd !== "string") {
        return workspaceTerminalService.getState(typeof payload?.terminalId === "string" ? payload.terminalId : undefined);
      }
      return workspaceTerminalService.setCwd(payload.cwd, {
        terminalId: typeof payload.terminalId === "string" ? payload.terminalId : undefined,
        onlyIfIdle: payload.onlyIfIdle === true,
      });
    },
  );

  return () => {
    offEvent();
    offOpen();
  };
}
