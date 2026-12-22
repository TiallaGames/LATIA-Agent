import { afterEach, expect, it } from "vitest";
import { mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { tmpdir } from "node:os";
import { configureStrataMtp, validStrataMtpPack } from "./strata";
import { prepareStrataRuntime } from "./strata";

const folders: string[] = [];
afterEach(async () => { for (const folder of folders.splice(0)) await rm(folder, { recursive: true, force: true }); });
async function fixture() {
  const folder = await mkdtemp(path.join(tmpdir(), "latia-mtp-")); folders.push(folder);
  await writeFile(path.join(folder, "dense.bin"), Buffer.alloc(16));
  await writeFile(path.join(folder, "dense.txt"), "tensor.weight f32 1 4 0 16\n");
  await writeFile(path.join(folder, "experts.bin"), Buffer.alloc(256));
  await writeFile(path.join(folder, "experts.txt"), "format native\ngu_type 2\nd_type 2\nn_expert 256\nn_embd 2048\nn_ff 512\nblob_bytes 1\n");
  return folder;
}

it("enables the registered native MTP head with the validated draft window and no lookup", async () => {
  const mtpPath = await fixture();
  const args = ["--spec", "4", "--suffix-draft", "6", "--max-context", "262144"];
  expect(await configureStrataMtp(args, { mtpPath }, "qwen4exp_q4_lite", false)).toEqual({ speculation: "mtp" });
  expect(args).toEqual(["--max-context", "262144", "--mtp", mtpPath, "--spec", "2", "--suffix-draft", "0", "--lookup-max-t", "0"]);
});

it("drops a lost or truncated head without blocking base inference and restores lookup defaults", async () => {
  const mtpPath = await fixture();
  expect(await validStrataMtpPack(mtpPath)).toBe(true);
  for (const file of ["dense.bin", "experts.bin"]) {
    const original = await readFile(path.join(mtpPath, file));
    await writeFile(path.join(mtpPath, file), Buffer.alloc(1));
    const args = ["--mtp", mtpPath, "--spec", "3", "--suffix-draft", "0", "--lookup-max-t", "0", "--max-context", "8192"];
    expect(await configureStrataMtp(args, {}, "qwen4exp_q4_lite", false)).toMatchObject({ speculation: "lookup", speculationFallback: "unavailable" });
    expect(args).toEqual(["--max-context", "8192", "--spec", "2"]);
    await writeFile(path.join(mtpPath, file), original);
  }
});

it("respects an opt-out and the bounded startup fallback without changing the pack", async () => {
  const mtpPath = await fixture();
  for (const [mtpEnabled, disabled] of [[false, false], [true, true]]) {
    const args = ["--spec", "2"];
    expect(await configureStrataMtp(args, { mtpPath, mtpEnabled }, "qwen4exp_q4_lite", disabled)).toMatchObject({ speculation: "lookup" });
    expect(args).not.toContain("--mtp");
    expect(await validStrataMtpPack(mtpPath)).toBe(true);
  }
});

it("leaves unrelated profiles alone and rejects invalid optional paths", async () => {
  const mtpPath = await fixture();
  const args = ["--spec", "0"];
  expect(await configureStrataMtp(args, { mtpPath }, "other", false)).toMatchObject({ speculation: "lookup" });
  expect(args).toEqual(["--spec", "0"]);
  expect(await validStrataMtpPack("relative")).toBe(false);
  expect(await validStrataMtpPack({} as string)).toBe(false);
  const incomplete = ["--spec", "2", "--mtp"];
  await configureStrataMtp(incomplete, {}, "qwen4exp_q4_lite", false);
  expect(incomplete).toEqual(["--spec", "2"]);
});

it("applies MTP to isolated launches and preserves the saved profile through fallback and cancellation", async () => {
  const mtpPath = await fixture();
  const profilePath = path.join(mtpPath, "profile.json");
  const original = JSON.stringify({ exe: process.execPath, arch: "qwen4exp_q4_lite", args: ["--max-context", "4096", "--spec", "2"] });
  await writeFile(profilePath, original);
  const runtime = { mtpPath, profilePath, modelPath: path.join(mtpPath, "model.gguf"), pythonPath: process.execPath, launcherPath: "strata.py", componentsDirectory: mtpPath };
  for (const disabled of [false, true]) {
    const launch = await prepareStrataRuntime(runtime, 262144, 19000, "secret", undefined, undefined, undefined, false, disabled);
    try {
      const config = JSON.parse(await readFile(launch.args[launch.args.indexOf("--config") + 1], "utf8"));
      expect(config.args.includes("--mtp")).toBe(!disabled);
      expect(config.args).toContain("262144");
      expect(launch.speculation).toBe(disabled ? "lookup" : "mtp");
    } finally { await launch.dispose(); }
  }
  const abort = new AbortController(); abort.abort();
  await expect(prepareStrataRuntime(runtime, 8192, 19000, "secret", abort.signal)).rejects.toMatchObject({ name: "AbortError" });
  expect(await readFile(profilePath, "utf8")).toBe(original);
});
