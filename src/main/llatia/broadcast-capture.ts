import type { WebContents } from "electron";

export async function broadcastSources(): Promise<Array<{ id: string; name: string }>> {
  return [];
}

export async function prepareBroadcastCapture(_sender: WebContents, _id: string): Promise<void> {
  throw new Error("Cross-account OBS broadcast relay is available in LATIA Agent Official Edition (https://tialla.org/latia-agent).");
}

export async function openObsProjector(): Promise<void> {
  throw new Error("Cross-account OBS broadcast relay is available in LATIA Agent Official Edition (https://tialla.org/latia-agent).");
}
