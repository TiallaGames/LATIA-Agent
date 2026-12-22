import { mkdir, readFile, rename, rm, stat, writeFile } from "node:fs/promises";
import { randomUUID } from "node:crypto";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { findStrataModel, strataRegistryPath, validStrataMtpPack } from "../../../src/main/local-inference/strata.ts";

export async function registerStrata(input) {
  const registry = path.resolve(input.registry || strataRegistryPath());
  const required = name => {
    if (typeof input[name] !== "string" || !path.isAbsolute(input[name])) throw Error(name + " must be an absolute path.");
    return path.resolve(input[name]);
  };
  const modelPath = required("modelPath"), profilePath = required("profilePath");
  const profile = JSON.parse(await readFile(profilePath, "utf8"));
  if (typeof profile.arch !== "string" || !profile.arch.startsWith("qwen4exp"))
    throw Error("Only a prepared Qwen4 Strata profile can be registered.");
  const args = profile.args;
  if (!Array.isArray(args)) throw Error("The profile has no engine arguments.");
  const native = args.indexOf("--native");
  if (native < 0 || typeof args[native + 1] !== "string" || path.resolve(args[native + 1]) !== modelPath)
    throw Error("The profile must reference this exact prepared GGUF view.");
  const weights = [...new Set([modelPath, ...(input.weights || []), ...(input.projectorPath ? [input.projectorPath] : [])].map(value => path.resolve(value)))];
  const mtpPath = input.mtpPath ? required("mtpPath") : undefined;
  if (mtpPath) {
    if (profile.arch !== "qwen4exp_q4_lite" || !await validStrataMtpPack(mtpPath)) throw Error("The Qwen4 native Q4_0/Q8_0 MTP pack is incomplete or incompatible.");
    for (const name of ["dense.bin", "dense.txt", "experts.bin", "experts.txt"]) weights.push(path.join(mtpPath, name));
  }
  let totalBytes = 0;
  for (const file of new Set(weights)) { const info = await stat(file); if (!info.isFile()) throw Error("Weight is not a file."); totalBytes += info.size; }
  const entry = {
    enabled: input.enable === true,
    ...(input.nodeArena===true ? {nodeArena:true} : {}),
    ...(mtpPath ? {mtpPath} : {}),
    modelPath, profilePath, pythonPath: required("pythonPath"), launcherPath: required("launcherPath"),
    componentsDirectory: required("componentsDirectory"),
    ...(input.projectorPath ? { projectorPath: required("projectorPath") } : {}),
    totalBytes,
  };
  let previous = { version: 1, enabled: false, models: [] };
  try { previous = JSON.parse(await readFile(registry, "utf8")); }
  catch (error) { if (error.code !== "ENOENT") throw error; }
  if (previous.version !== 1 || !Array.isArray(previous.models)) throw Error("Existing registry is invalid.");
  const compare = value => process.platform === "win32" ? path.resolve(value).toLowerCase() : path.resolve(value);
  const models = [...previous.models.filter(model => compare(model.modelPath) !== compare(modelPath)), entry];
  await mkdir(path.dirname(registry), { recursive: true, mode: 0o700 });
  const temporary = registry + "." + randomUUID() + ".tmp";
  try {
    await writeFile(temporary, JSON.stringify({ version: 1, enabled: true,
      models: models.map(model => model === entry ? { ...entry, enabled: true } : model) }, null, 2) + "\n", { mode: 0o600, flag: "wx" });
    if (!await findStrataModel(modelPath, temporary)) throw Error("The prepared model could not be validated.");
    const document = { version: 1, enabled: input.enable === true || previous.enabled === true, models };
    await writeFile(temporary, JSON.stringify(document, null, 2) + "\n", { mode: 0o600 });
    await rename(temporary, registry);
    return { registry, enabled: document.enabled && entry.enabled, modelPath, totalBytes };
  } finally { await rm(temporary, { force: true }); }
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  const input = { weights: [] };
  const fields = { "--model": "modelPath", "--profile": "profilePath", "--python": "pythonPath",
    "--launcher": "launcherPath", "--components": "componentsDirectory", "--projector": "projectorPath", "--registry": "registry", "--mtp": "mtpPath" };
  for (let i = 2; i < process.argv.length; i++) {
    const option = process.argv[i];
    if (option === "--enable") input.enable = true;
    else if (option === "--node-arena") input.nodeArena = true;
    else if (option === "--weight") input.weights.push(process.argv[++i]);
    else if (fields[option] && process.argv[i + 1]) input[fields[option]] = process.argv[++i];
    else throw Error("Usage: node register.mjs --model ABS_GGUF --profile ABS_JSON --python ABS_PYTHON --launcher ABS_STRATA_PY --components ABS_DIR [--weight ABS_FILE] [--registry ABS_JSON] [--mtp ABS_RT_DIR] [--enable] [--node-arena]");
  }
  console.log(JSON.stringify(await registerStrata(input)));
}
