import { spawnSync } from "node:child_process";
import { cpSync, existsSync } from "node:fs";
import { fileURLToPath } from "node:url";
import path from "node:path";
import { prepareLlamaServer } from "./prepare-llama-server.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const llama = process.env.LLATIA_LLAMA_SOURCE;
if (!llama || !existsSync(path.join(llama, "LLama", "LLamaSharp.csproj")))
  throw new Error("Set LLATIA_LLAMA_SOURCE to the matching patched LLamaSharp source checkout.");
const output = path.join(root, "resources", "llatia");
const runtimeDir = await prepareLlamaServer();
const args = ["publish", "LLATIA.Desktop/LLATIA.Desktop.csproj", "-c", "Release", "-r", process.platform === "darwin" ? "osx-arm64" : "win-x64", "--self-contained", "true",
  "--artifacts-path", process.env.LLATIA_BUILD_ARTIFACTS ?? path.join(root, ".artifacts", "llatia"), "-o", output, `-p:LlatiaLlamaSharpSource=${path.resolve(llama)}`];
if (process.env.LLATIA_LLAMA_NATIVE_DIR) args.push(`-p:LlamaCppNativeDir=${path.resolve(process.env.LLATIA_LLAMA_NATIVE_DIR)}`);
const result = spawnSync(process.env.LLATIA_DOTNET ?? "dotnet", args, { cwd: path.join(root, "backend", "llatia"), stdio: "inherit", windowsHide: true });
if (result.error) throw result.error;
if ((result.status ?? 1) === 0 && existsSync(path.join(runtimeDir, process.platform === "win32" ? "llama-server.exe" : "llama-server")))
  cpSync(runtimeDir, path.join(output, "llama-server"), { recursive: true });
process.exitCode = result.status ?? 1;
