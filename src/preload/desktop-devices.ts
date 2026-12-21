import type { LlatiaApi } from "../shared/llatia";

export const desktopDevices: NonNullable<LlatiaApi["devices"]> = async () => ({
  enabled: false,
  status: "Official Edition only",
  signedIn: false,
  peers: [],
  connecting: [],
});
