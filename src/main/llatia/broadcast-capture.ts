import type { WebContents } from "electron";

export async function broadcastSources(): Promise<Array<{ id: string; name: string }>> {
  return [];
}

export async function prepareBroadcastCapture(_sender: WebContents, _id: string): Promise<void> {
  throw new Error("Device screen sharing is available in LATIA Agent Official Edition (https://tialla.org/latia-agent).");
}
