import { expect, it, vi } from "vitest";
import { mkdtemp, readFile, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
const fixture = vi.hoisted(() => ({ home: "" }));
vi.mock("electron", () => ({ app: { getPath: () => fixture.home }, safeStorage: {
  isEncryptionAvailable: () => true,
  encryptString: (value: string) => Buffer.from("fixture:" + value),
  decryptString: (value: Buffer) => value.toString().replace(/^fixture:/, ""),
} }));
import { readBroadcastSettings, saveBroadcastSettings } from "./broadcast-settings";
it("persists the selected broadcast source atomically and isolates invitations by account", async () => {
  fixture.home = await mkdtemp(join(tmpdir(), "latia-broadcast-prefs-"));
  try {
    const code = "x".repeat(32);
    await Promise.all([saveBroadcastSettings("owner", {enabled:true,sourceName:"OBS Program"}),saveBroadcastSettings("owner",{code,portrait:true})]);
    expect(await readBroadcastSettings("owner")).toMatchObject({enabled:true,sourceName:"OBS Program",portrait:true,code});
    expect(await readBroadcastSettings("other")).toMatchObject({enabled:false,code:""});
    expect(await readFile(join(fixture.home,"broadcast-settings.json"),"utf8")).not.toContain(code);
    await saveBroadcastSettings("owner",{enabled:false,code:""});
    expect(await readBroadcastSettings("owner")).toMatchObject({enabled:false,code:""});
  } finally { await rm(fixture.home,{recursive:true,force:true}); }
});
