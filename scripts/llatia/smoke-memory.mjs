import { mkdtemp, mkdir, copyFile, writeFile } from "node:fs/promises";
import { spawnSync } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
await mkdir(path.join(root, ".artifacts"), { recursive: true });
const data = await mkdtemp(path.join(root, ".artifacts", "memory-probe-"));
const backend = path.join(root, "resources", "llatia");
const assemblies = ["LLATIA", "LLATIA.Agent", "LLATIA.Core", "LLATIA.Trust", "LLATIA.Observability", "LiteDB", "Microsoft.Extensions.Logging.Abstractions"];
const escape = value => value.replaceAll("&", "&amp;").replaceAll('"', "&quot;");
await writeFile(path.join(data, "Probe.csproj"), `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup><ItemGroup>${assemblies.map(name => `<Reference Include="${name}"><HintPath>${escape(path.join(backend, `${name}.dll`))}</HintPath></Reference>`).join("")}</ItemGroup></Project>`);
await copyFile(path.join(root, "scripts/llatia/memory-probe.cs"), path.join(data, "Program.cs"));
const result = spawnSync(process.env.LLATIA_DOTNET ?? "dotnet", ["run", "--project", path.join(data, "Probe.csproj"), "--", path.join(data, "data")], { cwd: root, stdio: "inherit", windowsHide: true });
if (result.error) throw result.error;
process.exitCode = result.status ?? 1;
