import { spawn, type ChildProcess } from "node:child_process";
import { randomBytes } from "node:crypto";
import { request as httpRequest } from "node:http";
import { access, mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import type { BackendRpcMethod, Connection, WorkspaceEvent } from "./backend-protocol";

const delay = (ms: number) =>
  new Promise<void>((resolve) => setTimeout(resolve, ms));

export class BackendClient {
  private child: ChildProcess | null = null;
  private directory: string | null = null;
  private token = "";
  private origin = "";
  private startPromise: Promise<void> | null = null;
  private eventsAbort: AbortController | null = null;
  private lastSequence = 0;
  private stopping = false;
  connection: Connection = {
    state: "offline",
    message: "Agent service has not started.",
  };

  constructor(
    private readonly executable: string | (() => Promise<string>),
    private readonly onEvent: (event: WorkspaceEvent) => void,
    private readonly onConnection: (event: Connection) => void,
    private readonly environment: NodeJS.ProcessEnv = {},
    private readonly prepareInvocation?: (method: BackendRpcMethod, params: Record<string, unknown>) => Promise<void>,
  ) {}

  private setConnection(connection: Connection) {
    this.connection = connection;
    this.onConnection(connection);
  }

  async start(): Promise<void> {
    if (this.startPromise) return this.startPromise;
    if (this.origin) return;
    this.startPromise = this.launch();
    try {
      await this.startPromise;
    } finally {
      this.startPromise = null;
    }
  }

  private async launch(): Promise<void> {
    this.stopping = false;
    this.setConnection({
      state: "connecting",
      message: "正在启动 Agent 后端…",
    });
    try {
      const executable = typeof this.executable === 'function' ? await this.executable() : this.executable;
      await access(executable);
      this.directory = await mkdtemp(path.join(tmpdir(), "llatia-workspace-"));
      const readyFile = path.join(this.directory, "ready.json");
      this.token = randomBytes(32).toString("hex");
      const child = spawn(executable, ["--workspace-backend"], {
        cwd: path.dirname(executable),
        windowsHide: true,
        stdio: "ignore",
        env: {
          ...process.env,
          ...this.environment,
          LLATIA_NODE_EXECUTABLE: process.execPath,
          LLATIA_NODE_MODULES: this.environment.LLATIA_NODE_MODULES ?? path
            .join(__dirname, "..", "node_modules")
            .replace(`app.asar${path.sep}`, `app.asar.unpacked${path.sep}`),
          LLATIA_WORKSPACE_TOKEN: this.token,
          LLATIA_WORKSPACE_READY_FILE: readyFile,
          LLATIA_WORKSPACE_PARENT: String(process.pid),
        },
      });
      this.child = child;
      let exited = false;
      let launchError: Error | null = null;
      child.once("error", (error) => {
        launchError = error;
        exited = true;
      });
      child.once("exit", () => {
        exited = true;
        if (this.child === child && !this.stopping) {
          this.origin = "";
          this.eventsAbort?.abort();
          this.setConnection({
            state: "offline",
            message: "Agent 后端已退出。",
          });
        }
      });
      const deadline = Date.now() + 90_000;
      while (Date.now() < deadline) {
        if (exited || this.stopping)
          throw launchError ?? new Error("Agent 后端在就绪前退出。");
        try {
          const ready = JSON.parse(await readFile(readyFile, "utf8")) as {
            port?: number;
            pid?: number;
            protocol?: number;
          };
          if (
            ready.pid !== child.pid ||
            ready.protocol !== 1 ||
            !Number.isInteger(ready.port) ||
            ready.port! < 1024 ||
            ready.port! > 65535
          )
            throw new Error("Agent 握手无效。");
          this.origin = `http://127.0.0.1:${ready.port}`;
          const health = await fetch(`${this.origin}/health`, {
            headers: this.headers(),
            signal: AbortSignal.timeout(3000),
          });
          if (!health.ok) throw new Error("Agent 握手验证失败。");
          this.lastSequence = 0;
          this.setConnection({
            state: "connected",
            message: "Agent 服务已连接",
          });
          this.eventsAbort = new AbortController();
          void this.consumeEvents(this.eventsAbort.signal);
          return;
        } catch {
          this.origin = "";
        }
        await delay(180);
      }
      throw new Error("Agent 启动超时。");
    } catch (error) {
      await this.stop();
      const message =
        error instanceof Error && error.message.includes("ENOENT")
          ? "Agent 后端尚未构建。请先运行 pnpm build:backend。"
          : error instanceof Error
            ? error.message
            : "Agent 启动失败。";
      this.setConnection({ state: "offline", message });
      throw new Error(message);
    }
  }

  private headers() {
    return {
      Authorization: `Bearer ${this.token}`,
      "Content-Type": "application/json",
    };
  }

  async invoke(
    method: BackendRpcMethod,
    params: Record<string, unknown> = {},
    signal?: AbortSignal,
  ): Promise<unknown> {
    await this.prepareInvocation?.(method, params ?? {});
    await this.start();
    const payload = JSON.stringify({ method, params });
    const json = method === "runtime.run"
      ? await this.postRpcWithoutTimeout(payload, signal)
      : await this.postRpc(payload, signal ?? AbortSignal.timeout(300_000));
    if (json.error)
      throw new Error(json.error);
    return json.result;
  }

  private async postRpc(payload: string, signal?: AbortSignal): Promise<{ result?: unknown; error?: string }> {
    const response = await fetch(`${this.origin}/rpc`, {
      method: "POST",
      headers: this.headers(),
      body: payload,
      signal,
    });
    const json = (await response.json()) as { result?: unknown; error?: string };
    if (!response.ok && !json.error) json.error = `Agent HTTP ${response.status}`;
    return json;
  }

  /** runtime.run 会等到整轮结束才返回响应头，不能走 fetch 默认的 300 秒 headersTimeout。 */
  private postRpcWithoutTimeout(payload: string, signal?: AbortSignal): Promise<{ result?: unknown; error?: string }> {
    return new Promise((resolve, reject) => {
      const url = new URL(`${this.origin}/rpc`);
      const request = httpRequest({
        hostname: url.hostname,
        port: url.port,
        path: url.pathname,
        method: "POST",
        headers: { ...this.headers(), "Content-Length": Buffer.byteLength(payload) },
      }, (response) => {
        const chunks: Buffer[] = [];
        response.on("data", (chunk) => chunks.push(Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk)));
        response.on("end", () => {
          try {
            const json = JSON.parse(Buffer.concat(chunks).toString("utf8")) as { result?: unknown; error?: string };
            if ((response.statusCode ?? 500) >= 400 && !json.error) json.error = `Agent HTTP ${response.statusCode}`;
            resolve(json);
          } catch (error) {
            reject(error);
          }
        });
      });
      const abort = () => {
        request.destroy();
        reject(signal?.reason ?? new DOMException("Aborted", "AbortError"));
      };
      if (signal?.aborted) {
        abort();
        return;
      }
      signal?.addEventListener("abort", abort, { once: true });
      request.setTimeout(0);
      request.on("error", (error) => { if (!signal?.aborted) reject(error); });
      request.on("close", () => signal?.removeEventListener("abort", abort));
      request.end(payload);
    });
  }

  async waitForSequence(sequence: number, signal?: AbortSignal): Promise<void> {
    const deadline = Date.now() + 15_000;
    while (this.lastSequence < sequence) {
      signal?.throwIfAborted();
      if (!this.origin || Date.now() > deadline) throw new Error("Agent 事件同步失败，请重新连接后重试。");
      await delay(25);
    }
  }

  private async consumeEvents(signal: AbortSignal): Promise<void> {
    while (!signal.aborted && this.origin) {
      try {
        const response = await fetch(
          `${this.origin}/events?after=${this.lastSequence}`,
          {
            headers: this.headers(),
            signal,
          },
        );
        if (!response.ok || !response.body)
          throw new Error(`Event connection ${response.status}`);
        const decoder = new TextDecoder();
        let buffer = "";
        const reader = response.body.getReader();
        try {
          while (!signal.aborted) {
            const { done, value } = await reader.read();
            if (done) break;
            buffer += decoder.decode(value, { stream: true });
            if (buffer.length > 4 * 1024 * 1024)
              throw new Error("Agent event frame is too large.");
            let index: number;
            while ((index = buffer.indexOf("\n\n")) >= 0) {
              const block = buffer.slice(0, index);
              buffer = buffer.slice(index + 2);
              const data = block
                .split("\n")
                .filter((line) => line.startsWith("data: "))
                .map((line) => line.slice(6))
                .join("\n");
              if (!data) continue;
              const event = JSON.parse(data) as WorkspaceEvent;
              if (
                !Number.isSafeInteger(event.sequence) ||
                typeof event.type !== "string"
              )
                continue;
              this.lastSequence = event.sequence;
              this.onEvent(event);
            }
          }
        } finally {
          reader.releaseLock();
        }
      } catch {
        if (signal.aborted) return;
      }
      await delay(700);
    }
  }

  async stop(): Promise<void> {
    this.stopping = true;
    this.eventsAbort?.abort();
    this.eventsAbort = null;
    const child = this.child;
    if (this.origin) {
      try {
        await fetch(`${this.origin}/shutdown`, {
          method: "POST",
          headers: this.headers(),
          signal: AbortSignal.timeout(3000),
        });
      } catch {
        /* Parent monitoring is the fallback. */
      }
    }
    this.origin = "";
    if (child?.pid && child.exitCode === null && child.signalCode === null) {
      const deadline = Date.now() + 18_000;
      while (
        child.exitCode === null &&
        child.signalCode === null &&
        Date.now() < deadline
      )
        await delay(150);
      if (child.exitCode === null && child.signalCode === null) child.kill();
    }
    if (
      this.directory &&
      path.dirname(path.resolve(this.directory)) === path.resolve(tmpdir()) &&
      path.basename(this.directory).startsWith("llatia-workspace-")
    ) {
      await rm(this.directory, { recursive: true, force: true }).catch(
        () => undefined,
      );
    }
    this.child = null;
    this.directory = null;
    this.token = "";
    this.setConnection({ state: "offline", message: "Agent 服务已停止。" });
  }
}
