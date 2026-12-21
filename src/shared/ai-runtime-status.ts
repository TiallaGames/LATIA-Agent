export type AiRuntimeKind = "local" | "cloud";
export type AiRuntimeState = "ready" | "loading" | "connecting" | "unloaded" | "unconfigured" | "failed";

export interface AiRuntimeStatus {
  kind: AiRuntimeKind;
  state: AiRuntimeState;
  detail?: string;
}
