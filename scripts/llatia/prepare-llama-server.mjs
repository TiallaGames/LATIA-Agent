import { createHash } from "node:crypto";
import { spawnSync } from "node:child_process";
import { createReadStream, existsSync } from "node:fs";
import { cp, mkdir, readdir, rm, stat } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import path from "node:path";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const tag = "b12977";
const cacheDir = path.join(root, ".cache", "llama-cpp", tag);
const runtimeDir = path.join(root, "backend", "llatia", "runtimes", "llama-server");
const marker = path.join(runtimeDir, "llama-server.exe");

const cudaZip = {
  name: `llama-${tag}-bin-win-cuda-13.5-x64.zip`,
  sha256: "9498ee96fc0f1864422d0d9cc82edb0d5e604e3dc1b4dc80560d356a5d623a6e",
};
const cudartZip = {
  name: "cudart-llama-bin-win-cuda-13.5-x64.zip",
  sha256: "c2bf4cc202bfbaaa7a0b75f5082457c3811326947bb216059b72839d844e9cba",
};
const cpuZip = {
  name: `llama-${tag}-bin-win-cpu-x64.zip`,
  sha256: "1c61e1b217253870cd32b1f8b066c8d9873776b30a3f26720f33468361dd78f8",
};

async function sha256(file) {
  const hash = createHash("sha256");
  for await (const chunk of createReadStream(file)) hash.update(chunk);
  return hash.digest("hex");
}

async function download(asset) {
  const destination = path.join(cacheDir, asset.name);
  if (existsSync(destination) && (await sha256(destination)) === asset.sha256) return destination;
  await mkdir(cacheDir, { recursive: true });
  const url = `https://github.com/ggml-org/llama.cpp/releases/download/${tag}/${asset.name}`;
  const result = spawnSync("curl.exe", ["-L", "--fail", "--retry", "3", "-o", destination, url], {
    stdio: "inherit",
    windowsHide: true,
  });
  if (result.status !== 0) throw new Error(`下载失败：${asset.name}`);
  const actual = await sha256(destination);
  if (actual !== asset.sha256) throw new Error(`校验失败：${asset.name}`);
  return destination;
}

async function extract(zip, destination) {
  await mkdir(destination, { recursive: true });
  const result = spawnSync("tar", ["-xf", zip, "-C", destination], { stdio: "inherit", windowsHide: true });
  if (result.status !== 0) throw new Error(`解压失败：${zip}`);
}

async function findServer(directory) {
  if (!existsSync(directory)) return null;
  const direct = path.join(directory, "llama-server.exe");
  if (existsSync(direct)) return directory;
  for (const entry of await readdir(directory, { withFileTypes: true })) {
    if (!entry.isDirectory()) continue;
    const nested = await findServer(path.join(directory, entry.name));
    if (nested) return nested;
  }
  return null;
}

async function copyRuntime(source) {
  await rm(runtimeDir, { recursive: true, force: true });
  await mkdir(runtimeDir, { recursive: true });
  await cp(source, runtimeDir, { recursive: true });
  if (!existsSync(marker)) throw new Error("llama-server.exe 未写入运行时目录。");
}

export async function prepareLlamaServer() {
  if (process.platform === "darwin") {
    const source = process.env.LLATIA_LLAMA_SERVER_SOURCE;
    const binary = source && path.join(source, "llama-server");
    if (!binary || !existsSync(binary)) throw new Error("Set LLATIA_LLAMA_SERVER_SOURCE to an official macOS ARM64 llama-server directory.");
    await rm(runtimeDir, { recursive: true, force: true });
    await mkdir(runtimeDir, { recursive: true });
    // A distributable bundle must not retain links into the build machine.
    await cp(source, runtimeDir, { recursive: true, dereference: true });
    return runtimeDir;
  }
  if (existsSync(marker) && (await stat(marker)).size > 0) return runtimeDir;

  const extractedCuda = path.join(root, ".cache", "llama-cpp-b12977", "cuda");
  if (await findServer(extractedCuda)) {
    await copyRuntime(extractedCuda);
    return runtimeDir;
  }

  await mkdir(cacheDir, { recursive: true });
  const preferCuda = process.env.LLATIA_LLAMA_SERVER_BACKEND !== "cpu";
  try {
    if (!preferCuda) throw new Error("cpu requested");
    const cudaArchive = await download(cudaZip);
    const cudartArchive = await download(cudartZip);
    const extractDir = path.join(cacheDir, "cuda");
    await rm(extractDir, { recursive: true, force: true });
    await extract(cudaArchive, extractDir);
    await extract(cudartArchive, extractDir);
    const source = await findServer(extractDir);
    if (!source) throw new Error("CUDA 压缩包中没有 llama-server.exe");
    await copyRuntime(source);
  } catch (error) {
    if (preferCuda) console.warn(`CUDA llama-server 准备失败，改用 CPU 运行时：${error.message}`);
    const cpuArchive = await download(cpuZip);
    const extractDir = path.join(cacheDir, "cpu");
    await rm(extractDir, { recursive: true, force: true });
    await extract(cpuArchive, extractDir);
    const source = await findServer(extractDir);
    if (!source) throw new Error("CPU 压缩包中没有 llama-server.exe");
    await copyRuntime(source);
  }
  return runtimeDir;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const directory = await prepareLlamaServer();
  console.log(directory);
}
