import { spawnSync } from "node:child_process";
import { existsSync, lstatSync, mkdirSync, rmSync } from "node:fs";
import { fileURLToPath } from "node:url";
import path from "node:path";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const output = path.join(root, "resources", "llatia");
const platforms = { win32: "win", darwin: "osx", linux: "linux" };
const platform = platforms[process.platform];
if (!platform || !["x64", "arm64"].includes(process.arch)) throw Error("Unsupported .NET build platform or architecture.");
for (const folder of [path.dirname(output), output])
  if (existsSync(folder) && lstatSync(folder).isSymbolicLink()) throw Error("Backend build output cannot be a link.");
if (path.relative(root, output) !== path.join("resources", "llatia")) throw Error("Unexpected backend output directory.");
rmSync(output, { recursive: true, force: true });
mkdirSync(output, { recursive: true });
const runtime = `${platform}-${process.arch}`;
const args = ["publish", "backend/llatia/LLATIA.Desktop/LLATIA.Desktop.csproj", "-c", "Release", "-r", runtime, "--self-contained", "true",
  "--artifacts-path", process.env.LLATIA_BUILD_ARTIFACTS ?? path.join(root, ".artifacts", "llatia"), "-o", output];
const result = spawnSync(process.env.LLATIA_DOTNET ?? "dotnet", args, { cwd: root, stdio: "inherit", windowsHide: true });
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;
