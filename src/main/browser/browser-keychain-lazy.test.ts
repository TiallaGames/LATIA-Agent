import { beforeEach, afterEach, expect, it, vi } from "vitest";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import path from "node:path";
import os from "node:os";
import type { Session } from "electron";
import { BrowserSessionPersistence } from "./browser-session-persistence";

const fixture = vi.hoisted(() => ({ folder: "", storage: {
  isEncryptionAvailable: vi.fn(() => true), getSelectedStorageBackend: () => "keychain",
  decryptStringAsync: vi.fn(async (_b: Buffer) => ({ result: "{}" })),
} }));
vi.mock("electron", () => ({ app: { getPath: () => fixture.folder }, safeStorage: fixture.storage }));
beforeEach(() => { fixture.folder=mkdtempSync(path.join(os.tmpdir(),"llatia-browser-keychain-")); vi.clearAllMocks(); fixture.storage.isEncryptionAvailable.mockReturnValue(true); });
afterEach(() => rmSync(fixture.folder,{recursive:true,force:true}));
it("missing and empty snapshots do not access Keychain or create a network session", async () => {
  const factory=vi.fn(() => ({}) as Session);
  expect(await new BrowserSessionPersistence().restore(factory)).toBeNull();
  writeFileSync(path.join(fixture.folder,"browser-session.enc"),Buffer.alloc(0));
  expect(await new BrowserSessionPersistence().restore(factory)).toBeNull();
  expect(fixture.storage.isEncryptionAvailable).not.toHaveBeenCalled(); expect(factory).not.toHaveBeenCalled();
});
it("a saved snapshot still fails closed when secure storage is unavailable", async () => {
  writeFileSync(path.join(fixture.folder,"browser-session.enc"),"synthetic-encrypted");
  fixture.storage.isEncryptionAvailable.mockReturnValue(false);
  const factory=vi.fn(() => ({}) as Session);
  expect(await new BrowserSessionPersistence().restore(factory)).toBeNull();
  expect(fixture.storage.decryptStringAsync).not.toHaveBeenCalled(); expect(factory).not.toHaveBeenCalled();
});
it("restores saved cookie snapshots through the secure decryptor on first use", async () => {
  writeFileSync(path.join(fixture.folder,"browser-session.enc"),"synthetic-encrypted");
  fixture.storage.decryptStringAsync.mockResolvedValue({result:JSON.stringify({version:1,activeTabId:"tab",tabs:[{id:"tab",url:"https://example.test/"}],sessionCookies:[{name:"synthetic",value:"test",domain:"example.test",path:"/",session:true,secure:true}]})});
  const set=vi.fn(async () => {}); const factory=vi.fn(() => ({cookies:{set}}) as unknown as Session);
  expect(await new BrowserSessionPersistence().restore(factory)).toMatchObject({activeTabId:"tab"});
  expect(factory).toHaveBeenCalledOnce(); expect(set).toHaveBeenCalledOnce();
});
