import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs/promises";
import net from "node:net";
import path from "node:path";
import { fileURLToPath } from "node:url";
import assert from "node:assert/strict";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const executable = process.env.LLATIA_BACKEND_EXECUTABLE ?? path.join(root, `resources/llatia/LLATIA.Desktop${process.platform === "win32" ? ".exe" : ""}`);
await fs.mkdir(path.join(root, ".artifacts"), { recursive: true });
const data = await fs.mkdtemp(path.join(root, ".artifacts/embedded-smoke-"));
const socket = net.createServer();
await new Promise(resolve => socket.listen(0, "127.0.0.1", resolve));
const port = socket.address().port;
await new Promise(resolve => socket.close(resolve));
const token = randomBytes(32).toString("hex");
let failure;
const launch = () => {
  const embedded = spawn(executable, ["--embedded"], {
  cwd: path.dirname(executable), windowsHide: true, stdio: ["ignore", "pipe", "pipe"],
  env: { ...process.env, LLATIA_USER_DATA_DIR: data, LLATIA_AGENT_PROFILE: "default", LLATIA_AGENT_HOME: path.join(data, "agent"), LLATIA_DATA_ROOT: path.join(data, "storage"),
    LLATIA_EMBED_PORT: String(port), LLATIA_EMBED_TOKEN: token, LLATIA_EMBED_PARENT: String(process.pid),
    LLATIA_EMBED_WORKSPACE: data, LLATIA_EMBED_EDITS: "0", LLATIA_EMBED_TERMINAL: "0", LLATIA_EMBED_TASK_MODEL: "0" },
  });
  embedded.stdout.on("data", chunk => { log = (log + chunk).slice(-12000); });
  embedded.stderr.on("data", chunk => { log = (log + chunk).slice(-12000); });
  embedded.once("error", error => { failure = error; });
  return embedded;
};
let log = "";
let child = launch();
const delay = ms => new Promise(resolve => setTimeout(resolve, ms));
const base = `http://127.0.0.1:${port}/api/companion/v1`;
const url = `${base}/status`;
const headers = { Authorization: `Bearer ${token}`, "Content-Type": "application/json" };
const waitReady = async () => {
  let ready = false;
  const started = Date.now();
  for (; Date.now() - started < 90000;) {
    if (failure) throw failure;
    if (child.exitCode !== null) throw new Error(`Embedded host exited (${child.exitCode})`);
    let response;
    try { response = await fetch(url, { headers: { Authorization: `Bearer ${token}` }, signal: AbortSignal.timeout(1500) }); }
    catch { await delay(200); continue; }
    if (response.ok) { await response.json(); ready = true; break; }
    await delay(200);
  }
  assert.ok(ready, "LATIA Companion host must become ready");
  console.log(`LATIA Companion ready after ${Date.now() - started} ms.`);
};
try {
  await waitReady();
  assert.equal((await fetch(url, { signal: AbortSignal.timeout(3000) })).status, 401);
  assert.equal((await fetch(url, { headers: { Authorization: "Bearer invalid" }, signal: AbortSignal.timeout(3000) })).status, 401);
  const memoryUrl = `${base}/memory/fixture-player`;
  const saved = await fetch(memoryUrl, { method: "POST", headers, body: JSON.stringify({ target: "memory", action: "add", content: "Player prefers tea." }) });
  assert.equal(saved.status, 200, await saved.text());
  const readMemory = async id => {
    const response = await fetch(`${base}/memory/${id}`, { headers });
    assert.equal(response.status, 200);
    return response.json();
  };
  assert.ok((await readMemory("fixture-player")).memory.includes("Player prefers tea."));
  assert.deepEqual((await readMemory("other-player")).memory, []);
  assert.equal((await fetch(memoryUrl)).status, 401);
  const rejected = await fetch(memoryUrl, { method: "POST", headers, body: JSON.stringify({ target: "memory", action: "add", content: "sk-proj-fixtureMemorySecret123456" }) });
  assert.equal(rejected.status, 400);
  const exited = new Promise(resolve => child.once("exit", resolve));
  child.kill();
  await exited;
  child = launch();
  await waitReady();
  assert.ok((await readMemory("fixture-player")).memory.includes("Player prefers tea."));
  assert.deepEqual((await readMemory("other-player")).memory, []);
  console.log("PASS LATIA --embedded: bearer authentication, memory write/read, player isolation, secret rejection, backend restart persistence.");
} finally {
  if (child.exitCode === null) {
    child.kill();
    await Promise.race([new Promise(resolve => child.once("exit", resolve)), delay(3000)]);
  }
  await fs.writeFile(path.join(data, "backend.log"), log);
}
