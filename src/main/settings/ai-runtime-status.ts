import type { AiRuntimeStatus } from "../../shared/ai-runtime-status";
import { isLlatiaRuntime } from "../../shared/llatia";
import { getLlatiaBackend, initializeLlatia, syncLlatiaContextWindows } from "../llatia/runtime";
import { loadModelSettings } from "./model-settings";

interface LocalModelStatus {
  state?: unknown;
  error?: string | null;
  modelName?: string | null;
  architecture?: string | null;
  contextLength?: number;
}

interface ModelCatalog {
  currentProvider?: string;
  providers?: Array<{ id: string; isAuthenticated?: boolean }>;
}

function localEndpoint(baseUrl: string): boolean {
  try {
    const url = new URL(baseUrl);
    return url.hostname === "127.0.0.1" || url.hostname === "localhost";
  } catch {
    return false;
  }
}

function localEngineState(value: unknown): string {
  if (typeof value === "number") return ["unloaded", "loading", "ready", "inferring"][value] ?? String(value);
  return String(value ?? "").trim().toLowerCase();
}

function localProvider(providerId: string): boolean {
  return providerId === "auto" || providerId === "local" || /local[-_]?llama/i.test(providerId);
}

export async function resolveAiRuntimeStatus(): Promise<AiRuntimeStatus> {
  const settings = loadModelSettings();
  if (!isLlatiaRuntime(settings)) {
    const kind = localEndpoint(settings.baseUrl) ? "local" : "cloud";
    if (settings.model?.trim() && settings.apiKey?.trim()) return { kind, state: "ready" };
    return { kind, state: kind === "local" ? "unloaded" : "unconfigured" };
  }

  try {
    await initializeLlatia();
    const backend = getLlatiaBackend();
    await backend.start();
    await syncLlatiaContextWindows().catch(() => undefined);
    if (backend.connection.state === "connecting") {
      return { kind: "local", state: "connecting", detail: backend.connection.message };
    }
    if (backend.connection.state !== "connected") {
      return { kind: "local", state: "failed", detail: backend.connection.message };
    }

    const profile = await backend.invoke("gateway.profile") as { mode?: string };
    if (profile.mode === "remote") return { kind: "cloud", state: "ready" };

    const [catalog, local] = await Promise.all([
      backend.invoke("model.catalog") as Promise<ModelCatalog>,
      backend.invoke("model.local.status") as Promise<LocalModelStatus>,
    ]);
    const provider = catalog.currentProvider ?? "";
    const engine = localEngineState(local.state);
    if (!localProvider(provider) && provider) {
      const current = catalog.providers?.find((item) => item.id === provider);
      if (current?.isAuthenticated) return { kind: "cloud", state: "ready" };
      return { kind: "cloud", state: "unconfigured" };
    }
    if (engine === "ready" || engine === "loaded" || engine === "inferring") {
      const detail = local.modelName
        ? `${local.modelName}${local.architecture ? ` · ${local.architecture}` : ""}`
        : undefined;
      return detail ? { kind: "local", state: "ready", detail } : { kind: "local", state: "ready" };
    }
    if (engine === "loading") return { kind: "local", state: "loading" };
    if (local.error) return { kind: "local", state: "failed", detail: local.error };
    return { kind: "local", state: "unloaded" };
  } catch (error) {
    return {
      kind: "local",
      state: "failed",
      detail: error instanceof Error ? error.message : String(error),
    };
  }
}
