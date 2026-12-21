import { methods, type BackendRpcMethod } from "./backend-protocol";

const internal = new Set<string>([
  "runtime.run", "runtime.history", "model.complete", "prompt.submit",
  "session.rewind", "voice.cloud", "voice.lastReply", "account.deviceTicket",
]);
const panel = new Set<string>(methods.filter(method => !internal.has(method)));

export function isPanelBackendMethod(method: unknown): method is BackendRpcMethod {
  return typeof method === "string" && panel.has(method);
}
