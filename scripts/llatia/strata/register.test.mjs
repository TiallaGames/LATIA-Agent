import assert from "node:assert/strict";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { test } from "node:test";
import { registerStrata } from "./register.mjs";

test("registers a prepared model without enabling it, preserves other entries, and enables only on explicit promotion", async () => {
  const folder = await mkdtemp(path.join(tmpdir(), "latia-strata-register-test-"));
  try {
    const input = { modelPath: path.join(folder, "Compact.gguf"), profilePath: path.join(folder, "profile.json"),
      pythonPath: process.execPath, launcherPath: path.join(folder, "strata.py"), componentsDirectory: folder,
      registry: path.join(folder, "models.json") };
    await writeFile(input.modelPath, "GGUFfixture"); await writeFile(input.launcherPath, "");
    await writeFile(input.profilePath, JSON.stringify({ arch: "qwen4exp_q4_lite", args: ["--native", input.modelPath] }));
    const other = { modelPath: path.join(folder, "Other.gguf"), enabled: true, profilePath: "untouched" };
    await writeFile(input.registry, JSON.stringify({ version: 1, enabled: true, models: [other] }));
    assert.equal((await registerStrata(input)).enabled, false);
    assert.equal((await registerStrata({ ...input, enable: true })).enabled, true);
    const document = JSON.parse(await readFile(input.registry, "utf8"));
    assert.equal(document.models.length, 2);
    assert.deepEqual(document.models[0], other);
    assert.equal(document.models[1].totalBytes, 11);
    const before = await readFile(input.registry, "utf8");
    await writeFile(input.profilePath, JSON.stringify({ arch: "qwen4exp_q4_lite", args: ["--native", "wrong.gguf"] }));
    await assert.rejects(registerStrata(input), /exact prepared/);
    assert.equal(await readFile(input.registry, "utf8"), before);
  } finally { await rm(folder, { recursive: true, force: true }); }
});
