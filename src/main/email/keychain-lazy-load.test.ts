import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import os from "node:os";
import path from "node:path";
import { GmailTokenStore } from "./gmail-token-store";
import { GmailClientConfigStore } from "./gmail-client-config-store";
import { TokenVault } from "../music/token-vault";

const fixture = vi.hoisted(() => ({ folder: "", touches: 0, storage: {
  isEncryptionAvailable: vi.fn(() => true), getSelectedStorageBackend: () => "keychain",
  encryptStringAsync: vi.fn(async (v: string) => Buffer.from("encrypted:" + v)),
  decryptStringAsync: vi.fn(async (v: Buffer) => ({ result: v.toString().replace(/^encrypted:/, "") })),
} }));
vi.mock("electron", () => ({ app: { getPath: () => fixture.folder }, get safeStorage() { fixture.touches++; return fixture.storage; } }));
beforeEach(() => {
  fixture.folder = mkdtempSync(path.join(os.tmpdir(), "llatia-keychain-lazy-"));
  fixture.touches = 0; vi.clearAllMocks(); fixture.storage.isEncryptionAvailable.mockReturnValue(true);
});
afterEach(() => rmSync(fixture.folder, { recursive: true, force: true }));

describe("unused credential stores", () => {
  it("does not initialize OS storage for unused Gmail and music", async () => {
    const tokens = new GmailTokenStore(); const config = new GmailClientConfigStore();
    const music = new TokenVault(fixture.folder);
    expect(fixture.touches).toBe(0);
    expect(await tokens.load()).toBeNull(); expect(await config.load()).toBeNull(); expect(await music.load()).toBeNull();
    expect(fixture.touches).toBe(0); expect(fixture.storage.isEncryptionAvailable).not.toHaveBeenCalled();
  });
  it("refuses existing encrypted data when secure storage is unavailable", async () => {
    writeFileSync(path.join(fixture.folder, "gmail-tokens.enc"), "encrypted:synthetic");
    writeFileSync(path.join(fixture.folder, "gmail-client-config.enc"), "encrypted:synthetic");
    fixture.storage.isEncryptionAvailable.mockReturnValue(false);
    await expect(new GmailTokenStore().load()).rejects.toThrow("GMAIL_SAFE_STORAGE_UNAVAILABLE");
    await expect(new GmailClientConfigStore().load()).rejects.toThrow("GMAIL_SAFE_STORAGE_UNAVAILABLE");
    expect(fixture.storage.decryptStringAsync).not.toHaveBeenCalled();
  });
  it("restores saved encrypted Gmail credentials", async () => {
    const tokens = { access_token: "synthetic-access", refresh_token: "synthetic-refresh" };
    const config = { clientId: "synthetic-client", clientSecret: "synthetic-secret" };
    await new GmailTokenStore().save(tokens); await new GmailClientConfigStore().save(config);
    expect(await new GmailTokenStore().load()).toEqual(tokens);
    expect(await new GmailClientConfigStore().load()).toEqual(config);
  });
});
