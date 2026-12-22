import assert from "node:assert/strict";
import { test } from "node:test";
import { mkdir, mkdtemp, readFile, rm, stat, writeFile } from "node:fs/promises";
import path from "node:path";
import { tmpdir } from "node:os";
import { prepareMtp } from "./prepare-mtp.mjs";

async function pack(root) {
  const folder = path.join(root, "rt"); await mkdir(folder, { recursive: true });
  await writeFile(path.join(folder, "dense.bin"), Buffer.alloc(16));
  await writeFile(path.join(folder, "dense.txt"), "tensor f32 1 4 0 16\n");
  await writeFile(path.join(folder, "experts.bin"), Buffer.alloc(256));
  await writeFile(path.join(folder, "experts.txt"), "format native\ngu_type 2\nd_type 2\nn_expert 256\nn_embd 2048\nn_ff 512\nblob_bytes 1\n");
}
async function fixture() {
  const folder = await mkdtemp(path.join(tmpdir(), "latia-mtp-prepare-"));
  const input = { modelPath: path.join(folder, "model.gguf"), gguf: path.join(folder, "mtp.gguf"), converter: path.join(folder, "convert.py"),
    python: process.execPath, output: path.join(folder, "mtp"), registry: path.join(folder, "models.json") };
  for (const file of [input.modelPath, input.gguf, input.converter]) await writeFile(file, "fixture");
  const profilePath = path.join(folder, "profile.json");
  await writeFile(profilePath, JSON.stringify({ arch: "qwen4exp_q4_lite", exe: process.execPath, args: ["--spec", "2"] }));
  const runtime = { enabled: true, modelPath: input.modelPath, pythonPath: process.execPath, launcherPath: input.converter, profilePath, componentsDirectory: folder, totalBytes: 1000 };
  await writeFile(input.registry, JSON.stringify({ version: 1, enabled: true, models: [runtime] }));
  return { folder, input, profilePath };
}

test("atomically prepares and enables a model-specific MTP pack, preserves profiles and reuses completed output", async () => {
  const { folder, input, profilePath } = await fixture();
  try {
    const original = await readFile(profilePath, "utf8"); let calls = 0;
    const convert = async (_python, _converter, _gguf, output) => { calls++; await pack(output); };
    const first = await prepareMtp(input, convert);
    assert.equal(first.speculation, "mtp"); assert.equal(first.spec, 2); assert.equal(calls, 1);
    const entry = JSON.parse(await readFile(input.registry, "utf8")).models[0];
    assert.equal(entry.mtpEnabled, true); assert.equal(entry.mtpPath, path.join(input.output, "rt"));
    assert.equal(entry.totalBytes, 1000 + first.bytes);
    await prepareMtp(input, convert);
    assert.equal(calls, 1); assert.equal(JSON.parse(await readFile(input.registry, "utf8")).models[0].totalBytes, entry.totalBytes);
    assert.equal(await readFile(profilePath, "utf8"), original);
  } finally { await rm(folder, { recursive: true, force: true }); }
});

test("keeps the base model registered on conversion failure or cancellation", async () => {
  const { folder, input } = await fixture();
  try {
    const before = await readFile(input.registry, "utf8");
    await assert.rejects(prepareMtp(input, async () => { throw Error("converter failed"); }), /converter failed/);
    assert.equal(await readFile(input.registry, "utf8"), before);
    await assert.rejects(stat(input.output), { code: "ENOENT" });
    const abort = new AbortController(); abort.abort();
    await assert.rejects(prepareMtp({ ...input, signal: abort.signal }, async () => { throw Error("must not run"); }), { name: "AbortError" });
    assert.equal(await readFile(input.registry, "utf8"), before);
  } finally { await rm(folder, { recursive: true, force: true }); }
});

test("does not overwrite concurrent registry changes or incomplete user output", async () => {
  const { folder, input } = await fixture();
  try {
    await assert.rejects(prepareMtp(input, async (_python, _converter, _gguf, output) => {
      await pack(output);
      const registry = JSON.parse(await readFile(input.registry, "utf8")); registry.note = "another editor";
      await writeFile(input.registry, JSON.stringify(registry));
    }), /registry changed/);
    assert.equal(JSON.parse(await readFile(input.registry, "utf8")).note, "another editor");
    const result = await prepareMtp(input, () => { throw Error("must reuse completed output"); });
    assert.equal(result.speculation, "mtp");
    const incomplete = path.join(folder, "incomplete"); await mkdir(incomplete); await writeFile(path.join(incomplete, "keep.txt"), "preserve");
    await assert.rejects(prepareMtp({ ...input, output: incomplete }, () => { throw Error("must not run"); }), /already exists/);
    assert.equal(await readFile(path.join(incomplete, "keep.txt"), "utf8"), "preserve");
  } finally { await rm(folder, { recursive: true, force: true }); }
});
