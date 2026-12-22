import { spawn } from "node:child_process";
import { mkdir, mkdtemp, readFile, rename, rm, stat, writeFile } from "node:fs/promises";
import path from "node:path";
import { pathToFileURL } from "node:url";
import { randomUUID } from "node:crypto";
import { findStrataModel, strataRegistryPath, validStrataMtpPack } from "../../../src/main/local-inference/strata.ts";

async function convert(python, converter, gguf, output, signal) {
  const env = { ...process.env, PYTHONUTF8: "1", PYTHONDONTWRITEBYTECODE: "1" };
  delete env.PYTHONHOME; delete env.PYTHONPATH;
  await new Promise((resolve, reject) => {
    const child = spawn(python, ["-B", converter, "--gguf", gguf, "--out", path.join(output, "rt"), "--experts", "native"],
      { env, windowsHide: true, shell: false, stdio: ["ignore", "inherit", "inherit"], signal });
    child.once("error", reject);
    child.once("exit", code => code === 0 ? resolve() : reject(Error("MTP preparation failed with exit code " + code)));
  });
}

export async function prepareMtp(input, runConverter = convert) {
  const absolute = name => {
    if (typeof input[name] !== "string" || !path.isAbsolute(input[name])) throw Error(name + " must be an absolute path.");
    return path.resolve(input[name]);
  };
  const modelPath = absolute("modelPath"), gguf = absolute("gguf"), python = absolute("python"), converter = absolute("converter"), output = absolute("output");
  const registry = path.resolve(input.registry || strataRegistryPath());
  const original = await readFile(registry, "utf8");
  const runtime = await findStrataModel(modelPath, registry);
  if (!runtime) throw Error("Register and enable this Strata model before preparing MTP.");
  const profile = JSON.parse(await readFile(runtime.profilePath, "utf8"));
  if (profile.arch !== "qwen4exp_q4_lite") throw Error("Neural MTP is supported here for the validated Qwen4 Q4 Lite profile only.");
  for (const file of [gguf, python, converter]) if (!(await stat(file)).isFile()) throw Error("MTP preparation input is not a file.");
  input.signal?.throwIfAborted();
  const mtpPath = path.join(output, "rt");
  if (!await validStrataMtpPack(mtpPath)) {
    try { await stat(output); throw Error("The output already exists but does not contain a complete MTP pack. Choose a new output directory."); }
    catch (error) { if (error.code !== "ENOENT") throw error; }
    await mkdir(path.dirname(output), { recursive: true });
    const temporary = await mkdtemp(path.join(path.dirname(output), ".latia-mtp-"));
    try {
      await runConverter(python, converter, gguf, temporary, input.signal);
      input.signal?.throwIfAborted();
      if (!await validStrataMtpPack(path.join(temporary, "rt"))) throw Error("The converter did not produce a complete native MTP pack.");
      await rename(temporary, output);
    } finally { await rm(temporary, { force: true, recursive: true }); }
  }
  input.signal?.throwIfAborted();
  const bytes = (await Promise.all(["dense.bin", "dense.txt", "experts.bin", "experts.txt"].map(name => stat(path.join(mtpPath, name))))).reduce((sum, file) => sum + file.size, 0);
  const document = JSON.parse(original);
  const normalize = file => process.platform === "win32" ? path.resolve(file).toLowerCase() : path.resolve(file);
  const entry = document.models.find(item => item && typeof item.modelPath === "string" && normalize(item.modelPath) === normalize(modelPath));
  Object.assign(entry, { mtpPath, mtpEnabled: true, mtpBytes: bytes, totalBytes: Math.max(0, (entry.totalBytes || 0) - (entry.mtpBytes || 0)) + bytes });
  const temporary = registry + "." + randomUUID() + ".tmp";
  try {
    await writeFile(temporary, JSON.stringify(document, null, 2) + "\n", { mode: 0o600, flag: "wx", signal: input.signal });
    if (await readFile(registry, "utf8") !== original) throw Error("The Strata registry changed during preparation; repeat to register the completed pack.");
    input.signal?.throwIfAborted();
    await rename(temporary, registry);
  } finally { await rm(temporary, { force: true }); }
  return { modelPath, mtpPath, bytes, speculation: "mtp", spec: 2 };
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
  const input = {};
  const fields = { "--model": "modelPath", "--gguf": "gguf", "--python": "python", "--converter": "converter", "--out": "output", "--registry": "registry" };
  for (let i = 2; i < process.argv.length; i++) {
    if (!fields[process.argv[i]] || !process.argv[i + 1]) throw Error("Usage: node prepare-mtp.mjs --model ABS_GGUF --gguf ABS_MTP_GGUF --python ABS_PYTHON --converter ABS_QWEN4_MTP_RT_PY --out ABS_OUTPUT [--registry ABS_JSON]");
    input[fields[process.argv[i]]] = process.argv[++i];
  }
  const abort = new AbortController();
  process.once("SIGINT", () => abort.abort());
  console.log(JSON.stringify(await prepareMtp({ ...input, signal: abort.signal })));
}
