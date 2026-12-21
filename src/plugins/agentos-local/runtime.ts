import { spawn } from "node:child_process";
import path from "node:path";

export interface AgentosRequest {
  action: "catalog" | "tool" | "review";
  name?: string;
  args?: Record<string, unknown>;
}

export type AgentosInvoke = (root: string, request: AgentosRequest, signal?: AbortSignal) => Promise<unknown>;

export function createAgentosInvoker(runtimeDir: string, executable = process.execPath): AgentosInvoke {
  return (root, request, signal) => new Promise((resolve, reject) => {
    if (signal?.aborted) return reject(new Error("AgentOS 操作已取消"));
    const env = { ...process.env, ELECTRON_RUN_AS_NODE: "1", AGENTOS_WORKSPACE_ROOT: root };
    // 不继承其他会话或外部 MCP 配置的数据目录。
    delete (env as NodeJS.ProcessEnv).AGENTOS_DATA_DIR;
    const child = spawn(executable, [path.join(runtimeDir, "latia-worker.mjs")], {
      cwd: root, env, windowsHide: true, stdio: ["pipe", "pipe", "pipe"],
    });
    let output = "";
    let errorText = "";
    let failure: Error | undefined;
    const stop = (error: Error) => { failure = error; child.kill(); };
    const cancel = () => stop(new Error("AgentOS 操作已取消"));
    const timer = setTimeout(() => stop(new Error("AgentOS 操作超时")), 180_000);
    signal?.addEventListener("abort", cancel, { once: true });
    child.stdout.setEncoding("utf8");
    child.stderr.setEncoding("utf8");
    child.stdout.on("data", (data: string) => {
      output += data;
      if (output.length > 4 * 1024 * 1024) stop(new Error("AgentOS 返回内容超出限制"));
    });
    child.stderr.on("data", (data: string) => { errorText = (errorText + data).slice(-2000); });
    child.stdin.on("error", () => {});
    child.once("error", (error) => { failure = error; });
    child.once("close", (code) => {
      clearTimeout(timer);
      signal?.removeEventListener("abort", cancel);
      if (failure) return reject(failure);
      if (code !== 0) return reject(new Error(errorText || `AgentOS 进程退出：${code}`));
      try {
        const response = JSON.parse(output) as { ok: boolean; result?: unknown; error?: string };
        if (!response.ok) return reject(new Error(response.error || "AgentOS 操作失败"));
        resolve(response.result);
      } catch (error) { reject(error); }
    });
    child.stdin.end(JSON.stringify(request));
  });
}
