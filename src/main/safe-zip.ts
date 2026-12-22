import { createWriteStream } from "node:fs";
import fs from "node:fs/promises";
import path from "node:path";
import { pipeline } from "node:stream/promises";
import { open, type Entry, type ZipFile } from "yauzl";

export async function extractSafeZip(archive: string, options: { dir: string; onEntry?: (entry: Entry) => void }) {
  const root = path.resolve(options.dir);
  await fs.mkdir(root, { recursive: true, mode: 0o700 });
  if ((await fs.lstat(root)).isSymbolicLink()) throw Error("Archive destination cannot be a link");
  const canonicalRoot = await fs.realpath(root);
  const zip = await new Promise<ZipFile>((resolve, reject) => open(archive,
    { lazyEntries: true, strictFileNames: true, validateEntrySizes: true }, (error, file) => error ? reject(error) : resolve(file!)));
  const seen = new Set<string>();
  let declaredBytes = 0;
  await new Promise<void>((resolve, reject) => {
    let done = false;
    const fail = (error: unknown) => { if (!done) { done = true; zip.close(); reject(error); } };
    zip.on("error", fail);
    zip.on("end", () => { if (!done) { done = true; resolve(); } });
    zip.on("entry", (entry: Entry) => {
      void (async () => {
        options.onEntry?.(entry);
        const name = entry.fileName.replace(/\/$/, "");
        const parts = name.split("/");
        if (!name || /[\\:\x00-\x1f]/.test(name) || parts.some(part => !part || part === "." || part === ".."
          || /[. ]$|^(?:con|prn|aux|nul|com\d|lpt\d)(?:\.|$)/i.test(part))) throw Error("Unsafe archive path");
        if (seen.has(name.toLowerCase()) || seen.size >= 100000) throw Error("Duplicate or excessive archive entries");
        seen.add(name.toLowerCase());
        const mode = entry.externalFileAttributes >>> 16;
        const type = mode & 0o170000;
        if (type !== 0 && type !== 0o100000 && type !== 0o040000) throw Error("Archive links and special files are not allowed");
        declaredBytes += entry.uncompressedSize;
        if (!Number.isSafeInteger(declaredBytes) || declaredBytes > 4 * 1024 ** 3) throw Error("Archive exceeds extraction budget");
        const directory = entry.fileName.endsWith("/");
        let parent = root;
        for (const part of parts.slice(0, directory ? undefined : -1)) {
          parent = path.join(parent, part);
          try { await fs.mkdir(parent, { mode: 0o700 }); } catch (error) { if ((error as NodeJS.ErrnoException).code !== "EEXIST") throw error; }
          const state = await fs.lstat(parent);
          if (state.isSymbolicLink() || !state.isDirectory()) throw Error("Archive parent cannot be a link or file");
        }
        if (directory) return;
        const canonicalParent = await fs.realpath(parent);
        const relative = path.relative(canonicalRoot, canonicalParent);
        if (relative.startsWith("..") || path.isAbsolute(relative)) throw Error("Archive escaped its destination");
        const input = await new Promise<NodeJS.ReadableStream>((ready, error) => zip.openReadStream(entry,
          (cause, stream) => cause ? error(cause) : ready(stream!)));
        await pipeline(input, createWriteStream(path.join(parent, parts.at(-1)!), {
          flags: "wx",
          mode: mode & 0o100 ? 0o700 : 0o600,
        }));
      })().then(() => { if (!done) zip.readEntry(); }, fail);
    });
    zip.readEntry();
  });
}
