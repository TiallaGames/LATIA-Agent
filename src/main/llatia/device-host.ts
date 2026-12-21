import type { TiallaAccountState } from "../../shared/llatia";

export class DeviceHost {
  constructor(_getBackend: () => unknown) {}
  async account(_state: TiallaAccountState): Promise<void> {}
  stop(): void {}
  async ticket(): Promise<never> {
    throw new Error("Cross-device link is available in LATIA Agent Official Edition (https://tialla.org/latia-agent).");
  }
  async disconnect(_id: string): Promise<void> {}
  async request(_uuid: string, _id: string, _name: string, _args: Record<string, unknown>): Promise<never> {
    throw new Error("Cross-device link is available in LATIA Agent Official Edition (https://tialla.org/latia-agent).");
  }
  async local(_action: string, _params?: Record<string, unknown>): Promise<Record<string, unknown>> {
    return { enabled: false, status: "Official Edition only", peers: [] };
  }
}
