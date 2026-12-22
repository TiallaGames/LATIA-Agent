import { afterEach, expect, it } from "vitest";
import fs from "node:fs/promises";
import path from "node:path";
import os from "node:os";
import { crc32 } from "node:zlib";
import { extractSafeZip } from "./safe-zip";

const roots: string[] = [];
afterEach(async () => { for (const root of roots.splice(0)) await fs.rm(root, { recursive: true, force: true }); });
function storedZip(entries: Array<{ name: string; text: string; mode?: number }>) {
  const local: Buffer[] = [], central: Buffer[] = [];
  let offset = 0;
  for (const entry of entries) {
    const name = Buffer.from(entry.name), data = Buffer.from(entry.text);
    const header = Buffer.alloc(30);
    header.writeUInt32LE(0x04034b50); header.writeUInt16LE(20, 4);
    header.writeUInt32LE(crc32(data), 14); header.writeUInt32LE(data.length, 18); header.writeUInt32LE(data.length, 22); header.writeUInt16LE(name.length, 26);
    local.push(header, name, data);
    const index = Buffer.alloc(46);
    index.writeUInt32LE(0x02014b50); index.writeUInt16LE(0x0314, 4); index.writeUInt16LE(20, 6);
    index.writeUInt32LE(crc32(data), 16); index.writeUInt32LE(data.length, 20); index.writeUInt32LE(data.length, 24); index.writeUInt16LE(name.length, 28);
    index.writeUInt32LE(((entry.mode ?? 0o100644) << 16) >>> 0, 38); index.writeUInt32LE(offset, 42);
    central.push(index, name); offset += header.length + name.length + data.length;
  }
  const table = Buffer.concat(central), end = Buffer.alloc(22);
  end.writeUInt32LE(0x06054b50); end.writeUInt16LE(entries.length, 8); end.writeUInt16LE(entries.length, 10);
  end.writeUInt32LE(table.length, 12); end.writeUInt32LE(offset, 16);
  return Buffer.concat([...local, table, end]);
}
async function fixture(entries: Parameters<typeof storedZip>[0]) {
  const root = await fs.mkdtemp(path.join(os.tmpdir(), "latia-safe-zip-")); roots.push(root);
  const archive = path.join(root, "input.zip"), dir = path.join(root, "output");
  await fs.writeFile(archive, storedZip(entries));
  return { root, archive, dir };
}

it("streams ordinary files and preserves the component index callback", async () => {
  const { archive, dir } = await fixture([{ name: "engine/run.txt", text: "ready" }]);
  const seen: string[] = [];
  await extractSafeZip(archive, { dir, onEntry: entry => { seen.push(entry.fileName); } });
  expect(await fs.readFile(path.join(dir, "engine/run.txt"), "utf8")).toBe("ready");
  expect(seen).toEqual(["engine/run.txt"]);
  await expect(extractSafeZip(archive, { dir })).rejects.toThrow();
});

it.each(["../escape.txt", "C:/outside.txt", "/absolute.txt", "nested\\escape.txt", "file:stream", "NUL.txt", "name. /file.txt"])("rejects unsafe archive path %s", async name => {
  const { archive, dir } = await fixture([{ name, text: "blocked" }]);
  await expect(extractSafeZip(archive, { dir })).rejects.toThrow();
});

it("rejects embedded symbolic links before writing their targets", async () => {
  const { root, archive, dir } = await fixture([{ name: "link", text: "../", mode: 0o120777 }, { name: "link/escape.txt", text: "blocked" }]);
  await expect(extractSafeZip(archive, { dir })).rejects.toThrow(/links/);
  await expect(fs.stat(path.join(root, "escape.txt"))).rejects.toThrow();
});

it("rejects existing parent junctions and leaves external files untouched", async () => {
  const { root, archive, dir } = await fixture([{ name: "link/escape.txt", text: "blocked" }]);
  const outside = path.join(root, "outside");
  await fs.mkdir(outside); await fs.mkdir(dir);
  await fs.symlink(outside, path.join(dir, "link"), process.platform === "win32" ? "junction" : "dir");
  await expect(extractSafeZip(archive, { dir })).rejects.toThrow(/link/);
  await expect(fs.stat(path.join(outside, "escape.txt"))).rejects.toThrow();
});
