import { access, mkdtemp, readFile, rmdir, stat, unlink, writeFile } from "node:fs/promises";
import { homedir, tmpdir } from "node:os";
import path from "node:path";


export interface StrataModelRuntime {
  nodeArena?: boolean;
  enabled?: boolean;
  modelPath: string;
  pythonPath: string;
  launcherPath: string;
  profilePath: string;
  componentsDirectory: string;
  projectorPath?: string;
  totalBytes?: number;
  mtpPath?: string;
  mtpEnabled?: boolean;
}
export interface PreparedLocalRuntime {
  shared?: boolean;
  expertMode?: "arena" | "mapped";
  speculation?: "mtp" | "lookup";
  speculationFallback?: string;
  command: string;
  args: string[];
  environment: NodeJS.ProcessEnv;
  kind: "Strata";
  modelId: string;
  dispose(): Promise<void>;
}
export function strataRegistryPath() {
  return process.env.LLATIA_STRATA_REGISTRY || path.join(
    process.env.LOCALAPPDATA || path.join(homedir(), ".local", "share"),
    "TIALLA", "LATIA-Agent", "strata", "models.json");
}
export async function findStrataModel(modelPath: string, registry = strataRegistryPath()): Promise<StrataModelRuntime | undefined> {
  let input: string;
  try {
    if ((await stat(registry)).size > 1024 * 1024) return;
    input = await readFile(registry, "utf8");
  } catch { return; }
  let document: { version: number; enabled?: boolean; models: StrataModelRuntime[] };
  try { document = JSON.parse(input); } catch { return; }
  if (!document || document.version !== 1 || !Array.isArray(document.models)) return;
  if (document.enabled !== true) return;
  const normalize = (file: string) => process.platform === "win32" ? path.resolve(file).toLowerCase() : path.resolve(file);
  const runtime = document.models.find(item => item && item.enabled !== false && typeof item.modelPath === "string" && path.isAbsolute(item.modelPath)
    && normalize(item.modelPath) === normalize(modelPath));
  if (!runtime) return;
  if (path.extname(runtime.modelPath).toLowerCase() !== ".gguf") throw Error("The prepared Strata model must be a GGUF view.");
  for (const name of ["modelPath", "pythonPath", "launcherPath", "profilePath", "componentsDirectory"] as const) {
    const value = runtime[name];
    if (typeof value !== "string" || !path.isAbsolute(value)) throw Error("Strata runtime paths must be absolute.");
    const info = await stat(value);
    if (name === "componentsDirectory" ? !info.isDirectory() : !info.isFile()) throw Error("Strata runtime component is missing: " + name);
  }
  if (runtime.projectorPath) {
    if (!path.isAbsolute(runtime.projectorPath)) throw Error("Strata projector path must be absolute.");
    await access(runtime.projectorPath);
  }
  return runtime;
}
export async function prepareStrataRuntime(runtime: StrataModelRuntime, context: number, port: number, key: string,
  signal?: AbortSignal, reserveMiB?:number,elastic?:boolean,preferArena=false,disableMtp=false): Promise<PreparedLocalRuntime> {
  if (!Number.isSafeInteger(context) || context < 256 || context > 1048576) throw Error("Invalid Strata context size.");
  if ((await stat(runtime.profilePath)).size > 1024 * 1024) throw Error("Strata model configuration is too large.");
  const config = JSON.parse(await readFile(runtime.profilePath, "utf8")) as Record<string, unknown>;
  if (typeof config.exe !== "string" || !path.isAbsolute(config.exe)) throw Error("Strata native engine is missing.");
  await access(config.exe);
  if (!Array.isArray(config.args) || config.args.some(value => typeof value !== "string"))
    throw Error("Strata engine arguments are invalid.");
  const args = [...config.args] as string[];
  signal?.throwIfAborted();
  const speculation = await configureStrataMtp(args, runtime, config.arch, disableMtp);
  // Only the node's private launch profile changes. A low-memory resident
  // tier cannot resize VRAM, so the original mapped profile is our fallback.
  let expertMode: PreparedLocalRuntime["expertMode"];
  if (runtime.nodeArena===true && elastic && config.arch==="qwen4exp_q4_lite" &&
      args.includes("--mmap-experts") && !args.some(arg=>["--ram-keep-gib","--resident-experts","--resident-cpu-experts"].includes(arg))) {
    expertMode=preferArena?"arena":"mapped";
    if (preferArena) {
      args.splice(args.indexOf("--mmap-experts"),1);
      args.push("--ram-keep-gib","2");
      if (!args.includes("--prompt-cache")) args.push("--prompt-cache","3");
      if (!args.includes("--adapt-async")) args.push("--adapt-async","1");
      config.env={...(config.env as Record<string,string>),STRATA_ARENA_RAM_WAIT_S:"2"};
    }
  }
  if (reserveMiB !== undefined && reserveMiB > 0) {
    const index=args.indexOf("--vram-reserve-mib");
    if (index<0) args.push("--vram-reserve-mib",String(reserveMiB));
    else {
      if (index!==args.lastIndexOf("--vram-reserve-mib") || !/^\d+$/.test(args[index+1]??""))
        throw Error("Invalid Strata VRAM reserve.");
      args[index+1]=String(Math.max(reserveMiB,Number(args[index+1])));
    }
  }
  const at = args.indexOf("--max-context");
  if (at >= 0) {
    if (at + 1 >= args.length || args.lastIndexOf("--max-context") !== at) throw Error("Strata context argument is invalid.");
    args[at + 1] = String(context);
  } else args.push("--max-context", String(context));
  Object.assign(config, { args, model_name: "strata", parallel: 1, host: "127.0.0.1", port, lazy_load: false });
  if (elastic!==undefined) config.vram_elastic=elastic;
  delete config.api_key; delete config.api_keys;
  signal?.throwIfAborted();
  const directory = await mkdtemp(path.join(tmpdir(), "latia-strata-"));
  const file = path.join(directory, "model.json");
  const dispose = async () => {
    try { await unlink(file); } catch (error) { if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error; }
    try { await rmdir(directory); } catch (error) { if ((error as NodeJS.ErrnoException).code !== "ENOENT") throw error; }
  };
  try {
    await writeFile(file, JSON.stringify(config), { mode: 0o600, flag: "wx", signal });
    signal?.throwIfAborted();
    const shared = path.extname(runtime.launcherPath).toLowerCase() === ".py";
    const coordinator = process.resourcesPath
      ? path.join(process.resourcesPath, "strata", "shared.py")
      : path.resolve(__dirname, "../../../../scripts/llatia/strata/shared.py");
    const developmentCoordinator = path.resolve("scripts/llatia/strata/shared.py");
    let sharedPath = coordinator;
    if (shared) {
      try { await access(sharedPath); } catch { sharedPath = developmentCoordinator; await access(sharedPath); }
    }
    return {
      shared,
      expertMode, ...speculation, command: runtime.pythonPath,
      args: [...(shared ? [sharedPath] : []), runtime.launcherPath, "serve", "--config", file, "--host", "127.0.0.1", "--port", String(port),
        "--parallel", "1", "--shutdown-timeout", "2"],
      kind: "Strata", modelId: "strata", dispose,
      environment: { STRATA_API_KEY: key, STRATA_COMPONENTS_DIR: runtime.componentsDirectory,
        PYTHONUTF8: "1", PYTHONIOENCODING: "utf-8", PYTHONDONTWRITEBYTECODE: "1", PYTHONHOME: undefined, PYTHONPATH: undefined },
    };
  } catch (error) { await dispose(); throw error; }
}


export async function validStrataMtpPack(directory: string): Promise<boolean> {
  if (typeof directory !== "string" || !path.isAbsolute(directory)) return false;
  try {
    const files = await Promise.all(["dense.bin", "dense.txt", "experts.bin", "experts.txt"].map(name => stat(path.join(directory, name))));
    if (files.some(file => !file.isFile() || file.size === 0) || files[1].size > 65536 || files[3].size > 65536) return false;
    const dense = await readFile(path.join(directory, "dense.txt"), "utf8");
    const rows = dense.trim().split(/\r?\n/).map(row => row.trim().split(/\s+/));
    if (!rows.length || rows.some(row => row.length !== 6 || !Number.isSafeInteger(Number(row[4])) || !Number.isSafeInteger(Number(row[5]))
      || Number(row[4]) < 0 || Number(row[5]) <= 0 || Number(row[4]) + Number(row[5]) > files[0].size)) return false;
    const experts = Object.fromEntries((await readFile(path.join(directory, "experts.txt"), "utf8")).trim().split(/\r?\n/).map(row => row.trim().split(/\s+/)));
    return experts.format === "native" && ["2", "8"].includes(experts.gu_type) && ["2", "8"].includes(experts.d_type)
      && Number(experts.n_expert) === 256 && Number(experts.n_embd) === 2048 && Number(experts.n_ff) === 512
      && Number(experts.blob_bytes) > 0 && Number(experts.blob_bytes) * 256 === files[2].size;
  } catch { return false; }
}

export async function configureStrataMtp(args: string[], runtime: { mtpPath?: string; mtpEnabled?: boolean }, arch: unknown, disabled: boolean) {
  const index = args.indexOf("--mtp");
  const directory = runtime.mtpPath ?? (index >= 0 ? args[index + 1] : undefined);
  const remove = (flag: string) => {
    for (let at = args.indexOf(flag); at >= 0; at = args.indexOf(flag)) args.splice(at, args[at + 1]?.startsWith("--") ? 1 : 2);
  };
  const set = (flag: string, value: string) => { remove(flag); args.push(flag, value); };
  if (!directory && index < 0) return { speculation: "lookup" as const };
  const ready = !disabled && runtime.mtpEnabled !== false && arch === "qwen4exp_q4_lite" && typeof directory === "string" && await validStrataMtpPack(directory);
  remove("--mtp"); remove("--mtp-hnorm");
  if (ready) {
    set("--mtp", directory); set("--spec", "2"); set("--suffix-draft", "0"); set("--lookup-max-t", "0");
    return { speculation: "mtp" as const };
  }
  if (index >= 0) { remove("--suffix-draft"); remove("--lookup-max-t"); set("--spec", "2"); }
  return { speculation: "lookup" as const, speculationFallback: disabled ? "startup" : runtime.mtpEnabled === false ? "disabled" : "unavailable" };
}
