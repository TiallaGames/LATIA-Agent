export interface LlatiaConnection {
  state: "offline" | "connecting" | "connected";
  message: string;
}

export interface LlatiaLocalModelStatus {
  state: string | number;
  path?: string | null;
  savedPath?: string | null;
  error?: string | null;
  modelName?: string | null;
  architecture?: string | null;
  totalBytes?: number;
  shardCount?: number;
  projectorPath?: string | null;
  hasVision?: boolean;
  contextLength?: number;
  gpuLayers?: number;
  moeCpuLayers?: number;
  flashAttention?: boolean;
  kCacheQuant?: string;
  vCacheQuant?: string;
  vramAdapter?: string | null;
  vramTotalGb?: number;
  vramManualGb?: number;
  llamaServerReady?: boolean;
  runtime?: string;
  llamaServerPath?: string | null;
}

export interface LlatiaDiscoveredModel {
  path: string;
  name: string;
  directory: string;
  architecture: string;
  totalBytes: number;
  shardCount: number;
  hasVision: boolean;
  projectorPath?: string | null;
  requiresServer: boolean;
  isLoaded: boolean;
  modifiedAt: number;
}

export interface LlatiaConversationSnapshot {
  contextUsage?: import("./context-usage").ContextUsageSnapshot | null;
  todos?: import("./todo-types").TodoItem[];
}

export interface LlatiaApi {
  broadcast(action: "settings" | "save-settings", params?: Record<string, unknown>): Promise<{ enabled: boolean; sourceId: string; sourceName: string; quality: number; portrait: boolean; code: string }>;
  broadcast(action: "ticket", params?: Record<string, unknown>): Promise<{ ticket: string }>;
  broadcast(action: "sources", params?: Record<string, unknown>): Promise<Array<{ id: string; name: string }>>;
  broadcast(action: "capture" | "projector", params?: Record<string, unknown>): Promise<void>;
  devices?(action: string, params?: Record<string, unknown>): Promise<{
    controls?:{permission:string;effort:string;efforts:string[];model:string};
    owner?:string; deviceKey?:string; title?:string; mode?:string; more?:boolean;
    sessions?: Array<{id:string; title:string; mode:string}>;
    rows?: Array<{role:string; text:string; sticker?:string}>;
    id?:string; task?:string;
    enabled?: boolean; status?: string; signedIn?:boolean; phone?: string; sharing?:string; image?: string; peers?:Array<{id:string;deviceKey?:string;name:string;type:"pc"|"phone";platform?:string}>; connecting?:Array<{id:string;name:string;platform?:string}> }>;
  onAccountChanged(callback: (state: TiallaAccountState) => void): () => void;
  status(): Promise<LlatiaConnection>;
  connect(): Promise<LlatiaConnection>;
  invoke<T = unknown>(method: string, params?: Record<string, unknown>): Promise<T>;
  selectModel(): Promise<string | null>;
  useAsDefault(): Promise<void>;
  conversationState?(conversationId: string): Promise<LlatiaConversationSnapshot | null>;
}

export interface TiallaAccountState {
  status: "signedOut" | "checking" | "signedIn" | "offline" | "signInRequired";
  profile?: { uuid: string; userid: string; username: string; email: string; isEmailVerified: boolean; avatarUrl?: string; displayName?: string } | null;
  message: string;
}

export const LLATIA_PROFILE_ID = "llatia-runtime";
export const LLATIA_LOCAL_PROFILE_ID = LLATIA_PROFILE_ID;
export const LLATIA_CLOUD_PROFILE_ID = "llatia-cloud";
export function isLlatiaRuntime(settings: { baseUrl?: string }): boolean {
  try {
    const url = new URL(settings.baseUrl ?? "");
    return url.protocol === "http:" && url.hostname === "127.0.0.1" && url.pathname === "/llatia/v1";
  } catch { return false; }
}
export function isLlatiaLocalProfile(profileId?: string): boolean {
  return profileId === LLATIA_LOCAL_PROFILE_ID;
}
export function isLlatiaCloudProfile(profileId?: string): boolean {
  return profileId === LLATIA_CLOUD_PROFILE_ID;
}
export function isLlatiaProfile(profileId?: string): boolean {
  return isLlatiaLocalProfile(profileId) || isLlatiaCloudProfile(profileId);
}
