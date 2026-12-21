import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';

const root = path.resolve(process.argv[2] ?? 'release/win-unpacked');
let bytes = 0;
const forbidden = [];
function walk(directory) {
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    const file = path.join(directory, entry.name);
    const relative = path.relative(root, file).replaceAll('\\', '/');
    if (/\.pdb$|\.dbg$|\.playwright\/node\/(linux-|darwin-|win32_arm64)|llatia\/runtimes\/win-x64\/native/.test(relative)) forbidden.push(relative);
    if (entry.isDirectory()) walk(file);
    else bytes += fs.statSync(file).size;
  }
}
walk(root);
assert.deepEqual(forbidden, [], 'Release must not contain legacy inference libraries, foreign Playwright nodes, or debug symbols');
const backend = path.join(root, 'resources/llatia');
for (const file of ['LLATIA.Desktop.exe', 'LLATIA.Core.dll', 'PluginHost/LLATIA.PluginHost.exe', '.playwright/node/win32_x64/node.exe', 'llama-server/llama-server.exe', 'llama-server/llama-server-impl.dll', 'llama-server/ggml-cpu-x64.dll', 'llama-server/ggml-cuda.dll', 'llama-server/cublas64_13.dll', 'llama-server/cublasLt64_13.dll'])
  assert.ok(fs.existsSync(path.join(backend, file)), `Required component missing: ${file}`);
for (const [file, args] of [['.playwright/node/win32_x64/node.exe', ['--version']], ['llama-server/llama-server.exe', ['--list-devices']]]) {
  const result = spawnSync(path.join(backend, file), args, { cwd: path.dirname(path.join(backend, file)), encoding: 'utf8', windowsHide: true, timeout: 60000 });
  assert.equal(result.status, 0, `${file}: ${result.error ?? result.stderr}`);
  console.log(`${file}: ${(result.stdout + result.stderr).trim()}`);
}
console.log(JSON.stringify({ releaseMiB: Math.round(bytes / 1048576), debugAndForeignRuntimes: false, cpuAndCudaLibraries: true }));
