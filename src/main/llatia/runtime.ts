import { app, BrowserWindow, dialog } from "electron";
import { createServer, type Server } from "node:http";
import { randomBytes, timingSafeEqual } from "node:crypto";
import path from "node:path";
import { existsSync } from "node:fs";
import { DeviceHost } from "./device-host";
import { executeDeviceCommand, completeDeviceCommand } from "./device-command";
import { readBroadcastSettings, saveBroadcastSettings } from "./broadcast-settings";
import { broadcastSources, prepareBroadcastCapture, openObsProjector } from "./broadcast-capture";
import { BackendClient } from "./backend-client";
import { type BackendRpcMethod, type WorkspaceEvent } from "./backend-protocol";
import { LLATIA_CLOUD_PROFILE_ID, LLATIA_LOCAL_PROFILE_ID, isLlatiaCloudProfile, isLlatiaLocalProfile } from "../../shared/llatia";
import { getPublicModelConfig, loadModelSettings, saveModelProfile, setDefaultModelProfile } from "../settings/model-settings";
import { ensureKimiCredentials } from "./kimi-credentials";
import { loadLlatiaBindings, saveLlatiaBindings } from "./bindings";
import { IPC } from "../../shared/ipc-channels";
import type { IpcScope } from "../application/ipc-scope";
import { reactChatWindow } from "../windows/window-state";
import { uiText } from "../ui-text";
import { isPanelBackendMethod } from "./panel-methods";
import { componentStore, componentEntry, ensureComponent, prepareLocalRuntime } from '../components/runtime-components';

const listeners = new Set<(event: WorkspaceEvent) => void>();
let client: BackendClient | undefined;
const devices = new DeviceHost(getLlatiaBackend);
let proxy: Server | undefined;
let initializing: Promise<void> | undefined;
let endpoint = "";
const token = randomBytes(32).toString("hex");

function executablePath(): string {
  if (process.env.LLATIA_BACKEND_EXECUTABLE) return path.resolve(process.env.LLATIA_BACKEND_EXECUTABLE);
  const binary = process.platform === "win32" ? "LLATIA.Desktop.exe" : "LLATIA.Desktop";
  const packaged = path.join(process.resourcesPath, "llatia", binary);
  const development = path.join(app.getAppPath(), "resources", "llatia", binary);
  return app.isPackaged || existsSync(packaged) ? packaged : development;
}

export function getLlatiaBackend(): BackendClient {
  if (!client) ensureKimiCredentials();
  return client ??= new BackendClient(() => ensureComponent('agent-core', executablePath()), event => {
    if (event.type === "account.changed") void devices.account(event.payload as unknown as import("../../shared/llatia").TiallaAccountState);
    if (event.type === "account.changed" && reactChatWindow && !reactChatWindow.isDestroyed())
      reactChatWindow.webContents.send("tialla:account-changed", event.payload);
    for (const listener of listeners) listener(event);
  }, connection => {
    if(connection.state==='connected')void client?.invoke('account.state').then(state=>{
      if(reactChatWindow&&!reactChatWindow.isDestroyed())reactChatWindow.webContents.send('tialla:account-changed',state);
    }).catch(()=>{});
  }, {
    LLATIA_DATA_ROOT: process.env.LLATIA_DATA_ROOT ?? path.join(app.getPath("userData"), "backend-data"),
    LLATIA_AGENT_HOME: process.env.LLATIA_AGENT_HOME ?? path.join(app.getPath("userData"), "agent"),
    LLATIA_NODE_MODULES: path.join(app.getAppPath(), "node_modules").replace(`app.asar${path.sep}`, `app.asar.unpacked${path.sep}`),
    LLATIA_MCP_FILESYSTEM_ENTRY: path.join(__dirname, "..", "filesystem-mcp.mjs").replace(`app.asar${path.sep}`, `app.asar.unpacked${path.sep}`),
    LLATIA_MCP_PLAYWRIGHT_ENTRY: path.join(path.dirname(require.resolve("@playwright/mcp/package.json")), "cli.js").replace(`app.asar${path.sep}`, `app.asar.unpacked${path.sep}`),
    ...(componentEntry('local-ai-cuda') ? { LLATIA_LLAMA_SERVER_GPU_EXECUTABLE: componentEntry('local-ai-cuda') } : {}),
  }, async (method, params) => {if(method === 'model.local.load') await prepareLocalRuntime(params);});
}

export function onLlatiaEvent(listener: (event: WorkspaceEvent) => void): () => void {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

async function startModelProxy(): Promise<void> {
  const server = createServer(async (request, response) => {
    const supplied = Buffer.from(request.headers.authorization ?? "");
    const expected = Buffer.from(`Bearer ${token}`);
    if (supplied.length !== expected.length || !timingSafeEqual(supplied, expected)) {
      response.writeHead(401).end(); return;
    }
    if (request.url === "/llatia/v1/devices" || request.url === "/llatia/v1/device-action") {
      if (request.headers.origin || !/^127\.0\.0\.1:\d+$/.test(request.headers.host || "")) { response.writeHead(403).end(); return; }
      try {
        const account = await getLlatiaBackend().invoke("account.state") as import("../../shared/llatia").TiallaAccountState;
        if (account.status !== "signedIn" || !account.profile?.isEmailVerified) { response.writeHead(403).end(); return; }
        let action = "status", params: Record<string, unknown> = {};
        if (request.url.endsWith("device-action") && request.method === "POST") {
          const chunks: Buffer[] = []; let bytes = 0;
          for await (const chunk of request) { bytes += chunk.length; if (bytes > 64000) { response.writeHead(413).end(); return; } chunks.push(Buffer.from(chunk)); }
          const input = JSON.parse(Buffer.concat(chunks).toString("utf8"));
          if (!input || typeof input.action !== "string" || !input.params || Array.isArray(input.params) || typeof input.params !== "object") throw Error("Invalid device action");
          action = input.action; params = input.params;
        } else if (request.url.endsWith("device-action") || request.method !== "GET") { response.writeHead(405).end(); return; }
        const result = await executeDeviceCommand(action, params);
        const current = await getLlatiaBackend().invoke("account.state") as import("../../shared/llatia").TiallaAccountState;
        if (current.status !== "signedIn" || current.profile?.uuid !== account.profile.uuid) { response.writeHead(403).end(); return; }
        response.writeHead(200, { "Content-Type": "application/json", "Cache-Control": "no-store" }).end(JSON.stringify(result));
      } catch (error) { response.writeHead(409, { "Content-Type": "application/json" }).end(JSON.stringify({ error: error instanceof Error ? error.message : "Remote request failed" })); }
      return;
    }
    if (request.method !== "POST" || request.url !== "/llatia/v1/chat/completions") {
      response.writeHead(404).end(); return;
    }
    const controller = new AbortController();
    response.once("close", () => { if (!response.writableEnded) controller.abort(); });
    try {
      const chunks: Buffer[] = [];
      let bytes = 0;
      for await (const chunk of request) {
        bytes += chunk.length;
        if (bytes > 16 * 1024 * 1024) { response.writeHead(413).end(); return; }
        chunks.push(Buffer.from(chunk));
      }
      const input = JSON.parse(Buffer.concat(chunks).toString("utf8"));
      const result = await getLlatiaBackend().invoke("model.complete", input, controller.signal) as {
        id: string; model: string; created: number; choices: Array<{ message: Record<string, unknown>; finish_reason: string }>; usage: unknown;
      };
      if (input.stream) {
        response.writeHead(200, { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" });
        const base = { id: result.id, object: "chat.completion.chunk", created: result.created, model: result.model };
        const message = result.choices[0].message;
        const delta = { ...message, ...(Array.isArray(message.tool_calls) ? { tool_calls: message.tool_calls.map((call, index) => ({ ...call, index })) } : {}) };
        response.write(`data: ${JSON.stringify({ ...base, choices: [{ index: 0, delta, finish_reason: null }] })}\n\n`);
        response.write(`data: ${JSON.stringify({ ...base, choices: [{ index: 0, delta: {}, finish_reason: result.choices[0].finish_reason }], usage: result.usage })}\n\n`);
        response.end("data: [DONE]\n\n");
      } else response.writeHead(200, { "Content-Type": "application/json" }).end(JSON.stringify(result));
    } catch (error) {
      if (!response.destroyed) response.writeHead(502, { "Content-Type": "application/json" }).end(JSON.stringify({ error: {
        message: error instanceof Error ? error.message : "Agent 模型服务不可用", type: "llatia_runtime_error",
      } }));
    }
  });
  await new Promise<void>((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => { server.off("error", reject); resolve(); });
  });
  proxy = server;
  const address = server.address();
  if (!address || typeof address === "string") throw new Error("Cannot start local model service.");
  endpoint = `http://127.0.0.1:${address.port}/llatia/v1`;
  const current = loadModelSettings();
  const existingLocal = current.modelProfiles?.find(profile => profile.id === LLATIA_LOCAL_PROFILE_ID);
  const existingCloud = current.modelProfiles?.find(profile => profile.id === LLATIA_CLOUD_PROFILE_ID);
  saveModelProfile({ ...existingLocal, id: LLATIA_LOCAL_PROFILE_ID, provider: "OpenAI", displayName: uiText("model.localAi"),
    baseUrl: endpoint, apiKey: token, model: "local", models: ["local", "llatia"], explicitTransport: "openai",
    ...(typeof existingLocal?.contextWindowTokens === "number" ? { contextWindowTokens: existingLocal.contextWindowTokens } : {}),
    multimodal: true });
  saveModelProfile({ ...existingCloud, id: LLATIA_CLOUD_PROFILE_ID, provider: "OpenAI", displayName: "云端 AI",
    baseUrl: endpoint, apiKey: token, model: existingCloud?.model && existingCloud.model !== "llatia" ? existingCloud.model : "cloud",
    models: existingCloud?.models?.length ? existingCloud.models : ["cloud"], explicitTransport: "openai",
    ...(typeof existingCloud?.contextWindowTokens === "number" ? { contextWindowTokens: existingCloud.contextWindowTokens } : {}),
    multimodal: true });
  notifyModelChanged();
}

export async function syncLlatiaContextWindows(): Promise<void> {
  const catalog = await getLlatiaBackend().invoke("model.catalog") as { currentProvider?: string; contextWindow?: number };
  const contextWindowTokens = typeof catalog.contextWindow === "number" && catalog.contextWindow >= 4096
    ? Math.round(catalog.contextWindow)
    : undefined;
  if (!contextWindowTokens) return;
  const id = localProviderId(catalog.currentProvider ?? "") ? LLATIA_LOCAL_PROFILE_ID : LLATIA_CLOUD_PROFILE_ID;
  const profile = loadModelSettings().modelProfiles?.find(item => item.id === id);
  if (!profile || profile.contextWindowTokens === contextWindowTokens) return;
  saveModelProfile({ ...profile, id, contextWindowTokens });
  notifyModelChanged();
}

function localProviderId(providerId: string): boolean {
  return providerId === "local" || /local[-_]?llama/i.test(providerId);
}

async function selectBoundModel(providerId: string, model: string, conversationId?: string): Promise<void> {
  const backend = getLlatiaBackend();
  const bindings = conversationId ? await loadLlatiaBindings() : undefined;
  const sessionId = conversationId ? bindings?.[conversationId]?.sessionId : undefined;
  const result = await backend.invoke("model.select", {
    providerId,
    model,
    ...(conversationId && bindings?.[conversationId]?.effort ? {effort:bindings[conversationId].effort} : {}),
    ...(sessionId ? { sessionId } : {}),
  }) as { session?: { id?: string } | null };
  if (conversationId && sessionId && result?.session?.id && result.session.id !== sessionId && bindings?.[conversationId]) {
    bindings[conversationId] = { ...bindings[conversationId], sessionId: result.session.id };
    await saveLlatiaBindings();
  }
}

export async function applyLlatiaProfileSelection(profileId?: string, model?: string, conversationId?: string): Promise<void> {
  if (!isLlatiaLocalProfile(profileId) && !isLlatiaCloudProfile(profileId)) return;
  await initializeLlatia();
  const backend = getLlatiaBackend();
  await backend.start();
  const catalog = await backend.invoke("model.catalog") as {
    currentProvider?: string;
    currentModel?: string;
    contextWindow?: number;
    providers?: Array<{ id: string; models?: Array<{ model: string; isAuthenticated?: boolean; isVisible?: boolean }> }>;
  };
  if (isLlatiaLocalProfile(profileId)) {
    const local = catalog.providers?.find(provider => localProviderId(provider.id));
    const choice = local?.models?.find(item => item.isAuthenticated !== false) ?? local?.models?.[0];
    if (!local || !choice) return;
    await selectBoundModel(local.id, choice.model, conversationId);
    await syncLlatiaContextWindows();
    return;
  }
  const cloudModels = (catalog.providers ?? [])
    .filter(provider => !localProviderId(provider.id))
    .flatMap(provider => (provider.models ?? [])
      .filter(item => item.isVisible !== false && item.isAuthenticated)
      .map(item => ({ providerId: provider.id, model: item.model })));
  if (!cloudModels.length) throw new Error("云端 AI 尚未配置，请先在设置中填写服务商凭据。");
  const requested = model && model !== "cloud" ? cloudModels.find(item => item.model === model) : undefined;
  const current = cloudModels.find(item => item.providerId === catalog.currentProvider && item.model === catalog.currentModel);
  const choice = requested ?? current ?? cloudModels[0]!;
  await selectBoundModel(choice.providerId, choice.model, conversationId);
  try { await backend.invoke("model.local.unload"); } catch { /* 云端回合不需要继续占用本机模型。 */ }
  const cloud = loadModelSettings().modelProfiles?.find(profile => profile.id === LLATIA_CLOUD_PROFILE_ID);
  if (cloud) {
    saveModelProfile({
      ...cloud,
      id: LLATIA_CLOUD_PROFILE_ID,
      model: choice.model,
      models: [...new Set(cloudModels.map(item => item.model))],
    });
    notifyModelChanged();
  }
  await syncLlatiaContextWindows();
}

function notifyModelChanged(): void {
  for (const window of BrowserWindow.getAllWindows()) {
    if (!window.isDestroyed()) window.webContents.send(IPC.MODEL_CONFIG_CHANGED, getPublicModelConfig());
  }
}

export function initializeLlatia(): Promise<void> {
  return initializing ??= startModelProxy().catch(error => { initializing = undefined; throw error; });
}

export async function stopLlatia(): Promise<void> {
  devices.stop();
  proxy?.closeAllConnections();
  if (proxy) await new Promise<void>(resolve => proxy!.close(() => resolve()));
  proxy = undefined;
  await client?.stop();
}



export function registerLlatiaIpc(ipc: IpcScope): void {
  function trusted(event: Electron.IpcMainInvokeEvent): void {
    const window = BrowserWindow.fromWebContents(event.sender);
    const url = event.senderFrame?.url ?? "";
    if (!window || window !== reactChatWindow || event.senderFrame !== event.sender.mainFrame || !(url.startsWith("file:") || /^http:\/\/localhost:\d+\//.test(url)))
      throw new Error("Untrusted LLATIA caller.");
  }
  ipc.handle('runtime:components-status', event => {trusted(event);return componentStore()?.statuses() ?? [];});
  ipc.handle('runtime:components-install', async (event,id:string) => {trusted(event);await componentStore()?.ensure(id);return componentStore()?.statuses() ?? [];});
  ipc.handle('runtime:components-cancel', (event,id:string) => {trusted(event);componentStore()?.cancel(id);});
  const deviceWindows = new WeakSet<Electron.WebContents>();
  ipc.handle("llatia:device-command-reply", (event, id: string, result: unknown, error?: string) => {
    trusted(event); completeDeviceCommand(event.sender, id, result, error);
  });
  ipc.handle("llatia:broadcast", async (event, action: string, params: Record<string, unknown> = {}) => {
    trusted(event);
    const state = await getLlatiaBackend().invoke("account.state") as import("../../shared/llatia").TiallaAccountState;
    await devices.account(state);
    if (state.status !== "signedIn" || !state.profile?.isEmailVerified) throw Error("Sign in with a verified TIALLA account");
    if (action === "ticket") return devices.ticket();
    if (action === "settings") return readBroadcastSettings(state.profile.uuid);
    if (action === "save-settings") return saveBroadcastSettings(state.profile.uuid, params);
    if (action === "sources") return broadcastSources();
    if (action === "capture" && typeof params.id === "string") return prepareBroadcastCapture(event.sender, params.id);
    if (action === "projector") return openObsProjector();
    throw Error("Unknown broadcast operation");
  });
  ipc.handle("llatia:device-internal", async (event, op:string, uuid:string, id:string, name:string, args:Record<string,unknown>)=>{
    trusted(event);
    if(op==="disconnect")return devices.disconnect(id);
    const state=await getLlatiaBackend().invoke("account.state") as import("../../shared/llatia").TiallaAccountState;
    await devices.account(state);
    if (op === "ticket") {
      const sender = event.sender;
      if (!deviceWindows.has(sender)) {
        deviceWindows.add(sender);
        sender.on("render-process-gone", () => devices.stop());
        sender.on("did-start-navigation", (_event: Electron.Event, _url: string, inPlace: boolean, mainFrame: boolean) => {
          if (mainFrame && !inPlace) devices.stop();
        });
        sender.once("destroyed", () => devices.stop());
      }
      return devices.ticket();
    }
    if(op==="request")return devices.request(uuid,id,name,args);
    throw Error("未知操作");
  });
  ipc.handle("llatia:devices", async (event, action:string, params:Record<string,unknown>={}) => {
    trusted(event);
    const state = await getLlatiaBackend().invoke("account.state") as import("../../shared/llatia").TiallaAccountState;
    await devices.account(state);
    return devices.local(action,params);
  });
  ipc.handle("llatia:status", event => { trusted(event); return getLlatiaBackend().connection; });
  ipc.handle("llatia:connect", async event => { trusted(event); await initializeLlatia(); await getLlatiaBackend().start(); await syncLlatiaContextWindows(); return getLlatiaBackend().connection; });
  ipc.handle("llatia:default", async event => {
    trusted(event);
    await initializeLlatia();
    const backend = getLlatiaBackend();
    await backend.start();
    await syncLlatiaContextWindows();
    const catalog = await backend.invoke("model.catalog") as {
      currentProvider?: string;
      currentModel?: string;
      providers?: Array<{ id: string; models?: Array<{ model: string; isAuthenticated?: boolean; isVisible?: boolean }> }>;
    };
    const activeProvider = catalog.currentProvider ?? "";
    const activeIsNonLocal = Boolean(activeProvider) && !localProviderId(activeProvider);
    const activeAuthenticated = activeIsNonLocal && (catalog.providers ?? [])
      .some(provider => provider.id === activeProvider && (provider.models ?? []).some(item => item.isAuthenticated));
    if (activeAuthenticated) {
      setDefaultModelProfile(LLATIA_CLOUD_PROFILE_ID);
      await applyLlatiaProfileSelection(LLATIA_CLOUD_PROFILE_ID, catalog.currentModel);
    } else {
      setDefaultModelProfile(LLATIA_LOCAL_PROFILE_ID);
      await applyLlatiaProfileSelection(LLATIA_LOCAL_PROFILE_ID);
    }
    notifyModelChanged();
  });
  ipc.handle("llatia:rpc", async (event, method: string, params: Record<string, unknown> = {}) => {
    trusted(event);
    if (!isPanelBackendMethod(method) || !params || typeof params !== "object" || Array.isArray(params)) throw new Error("Unsupported LLATIA operation.");
    const result=await getLlatiaBackend().invoke(method as BackendRpcMethod, params);
    if(method==="account.state"||method==="account.login"||method==="account.logout") void devices.account(result as import("../../shared/llatia").TiallaAccountState);
    return result;
  });
  ipc.handle("llatia:select-model", async event => {
    trusted(event);
    const result = await dialog.showOpenDialog(BrowserWindow.fromWebContents(event.sender)!, {
      title: uiText("dialog.pickGguf"), properties: ["openFile"], filters: [{ name: "GGUF", extensions: ["gguf"] }],
    });
    return result.canceled ? null : result.filePaths[0] ?? null;
  });
  ipc.handle("llatia:conversation-state", async (event, conversationId: string) => {
    trusted(event);
    if (typeof conversationId !== "string" || !conversationId.trim()) return null;
    const { getLlatiaConversationSnapshot } = await import("./agent-adapter.js");
    return getLlatiaConversationSnapshot(conversationId);
  });
}
