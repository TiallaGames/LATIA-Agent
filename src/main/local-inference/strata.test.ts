import { afterEach, expect, it } from "vitest";
import { access, mkdtemp, readFile, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import path from "node:path";
import { findStrataModel, prepareStrataRuntime } from "./strata";

const folders: string[] = [];
afterEach(async () => { for (const folder of folders.splice(0)) await rm(folder, { recursive: true, force: true }); });
async function fixture() {
  const folder = await mkdtemp(path.join(tmpdir(), "latia-strata-test-"));
  folders.push(folder);
  const runtime = {
    modelPath: path.join(folder, "Qwen4-Compact.gguf"), pythonPath: process.execPath,
    launcherPath: path.join(folder, "strata.py"), profilePath: path.join(folder, "profile.json"),
    componentsDirectory: folder,
  };
  await writeFile(runtime.modelPath, "GGUFfixture");
  await writeFile(runtime.launcherPath, "");
  await writeFile(runtime.profilePath, JSON.stringify({
    exe: process.execPath, args: ["--pack", folder, "--max-context", "4096"],
    api_key: "old-private-key", api_keys: { "old-other-key": {} }, host: "0.0.0.0", parallel: 8,
  }));
  const registry = path.join(folder, "models.json");
  await writeFile(registry, JSON.stringify({ version: 1, enabled: true, models: [runtime] }));
  return { folder, runtime, registry };
}

it("selects only an explicitly registered model and preserves unrelated GGUF routing", async () => {
  const { runtime, registry } = await fixture();
  expect(await findStrataModel(runtime.modelPath, registry)).toMatchObject(runtime);
  expect(await findStrataModel(path.join(path.dirname(registry), "Qwen3.5.gguf"), registry)).toBeUndefined();
  expect(await findStrataModel(runtime.modelPath, registry + ".missing")).toBeUndefined();
  await writeFile(registry, JSON.stringify({ version: 1, enabled: false, models: [runtime] }));
  expect(await findStrataModel(runtime.modelPath, registry)).toBeUndefined();
});

it("uses full expert memory only for opted-in dynamic Q4 Lite nodes and preserves mapped fallback",async()=>{
  const {runtime}=await fixture();
  const original=JSON.stringify({exe:process.execPath,arch:"qwen4exp_q4_lite",args:["--mmap-experts","--prompt-cache","4"]});
  await writeFile(runtime.profilePath,original);
  for(const [enabled,prefer,elastic] of [[true,true,true],[false,true,true],[true,false,true],[true,true,false]]){
    const launch=await prepareStrataRuntime({...runtime,nodeArena:enabled},262144,18000,"key",undefined,4096,elastic,prefer);
    try{
      const {args}=JSON.parse(await readFile(launch.args[launch.args.indexOf("--config")+1],"utf8"));
      if(enabled && prefer && elastic){
        expect(launch.expertMode).toBe("arena");
        expect(args).not.toContain("--mmap-experts");
        expect(args[args.indexOf("--ram-keep-gib")+1]).toBe("2");
        expect(args.filter((x:string)=>x==="--prompt-cache")).toHaveLength(1);
      }else expect(args).toContain("--mmap-experts");
    }finally{await launch.dispose();}
  }
  expect(await readFile(runtime.profilePath,"utf8")).toBe(original);
});

it("does not let another model's missing runtime block a valid registered model", async () => {
  const { runtime, registry, folder } = await fixture();
  await writeFile(registry, JSON.stringify({ version: 1, enabled: true, models: [
    { ...runtime, modelPath: path.join(folder, "missing.gguf"), pythonPath: "missing" }, runtime,
  ] }));
  expect(await findStrataModel(runtime.modelPath, registry)).toMatchObject(runtime);
});

it("keeps ordinary GGUF models usable when an optional registry is malformed or unavailable", async () => {
  const { runtime, registry } = await fixture();
  for (const content of ["{", "null", "[]", JSON.stringify({ version: 2, enabled: true, models: [] }),
    JSON.stringify({ version: 1, enabled: true, models: null }), " ".repeat(1024 * 1024 + 1)]) {
    await writeFile(registry, content);
    expect(await findStrataModel(runtime.modelPath, registry)).toBeUndefined();
  }
  await writeFile(registry, JSON.stringify({ version: 1, enabled: true, models: [null, 1, { enabled: false, ...runtime }] }));
  expect(await findStrataModel(runtime.modelPath, registry)).toBeUndefined();
  await writeFile(registry, JSON.stringify({ version: 1, enabled: true, models: [{ ...runtime, pythonPath: path.join(path.dirname(registry), "missing") }] }));
  await expect(findStrataModel(runtime.modelPath, registry)).rejects.toMatchObject({ code: "ENOENT" });
});

it("isolates each launch, overrides context, preserves the source profile and keeps keys out of files and arguments", async () => {
  const { runtime } = await fixture();
  const original = await readFile(runtime.profilePath, "utf8");
  const first = await prepareStrataRuntime(runtime, 8192, 19001, "new-private-key");
  const second = await prepareStrataRuntime(runtime, 262144, 19002, "other-private-key", undefined, 6144, true);
  const configFile = (launch: typeof first) => launch.args[launch.args.indexOf("--config") + 1];
  try {
    const secondConfig = JSON.parse(await readFile(configFile(second), "utf8"));
    expect(secondConfig.vram_elastic).toBe(true);
    expect(secondConfig.args.slice(-4)).toEqual(["--max-context", "262144", "--vram-reserve-mib", "6144"]);
    const file = await readFile(configFile(first), "utf8");
    const config = JSON.parse(file);
    expect(config.args).toContain("8192");
    expect(config).toMatchObject({ host: "127.0.0.1", port: 19001, parallel: 1, lazy_load: false });
    expect(file).not.toMatch(/private-key|old-other-key/);
    expect(first.args.join(" ")).not.toContain("new-private-key");
    expect(first.environment.STRATA_API_KEY).toBe("new-private-key");
    expect(first.environment.PYTHONHOME).toBeUndefined();
    expect(await readFile(runtime.profilePath, "utf8")).toBe(original);
    await first.dispose();
    await expect(access(configFile(first))).rejects.toMatchObject({ code: "ENOENT" });
    await expect(access(configFile(second))).resolves.toBeUndefined();
  } finally { await first.dispose(); await second.dispose(); }
});

it("rejects ambiguous context flags and cancels before creating a runtime configuration", async () => {
  const { runtime } = await fixture();
  const abort = new AbortController(); abort.abort();
  await expect(prepareStrataRuntime(runtime, 8192, 19001, "key", abort.signal)).rejects.toMatchObject({ name: "AbortError" });
  await writeFile(runtime.profilePath, JSON.stringify({ exe: process.execPath, args: ["--max-context", "4096", "--max-context", "8192"] }));
  await expect(prepareStrataRuntime(runtime, 16384, 19001, "key")).rejects.toThrow(/context/);
});
