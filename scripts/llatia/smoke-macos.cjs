// Starts the real backend with the normal parent/token handshake and isolated data.
const path = require('node:path');
const fs = require('node:fs');
const os = require('node:os');
const root = path.resolve(__dirname, '../..');
const { BackendClient } = require(path.join(root, 'dist/main/main/llatia/backend-client.js'));
const data = fs.mkdtempSync(path.join(os.tmpdir(), 'llatia-mac-smoke-'));
const executable = path.resolve(process.argv[2] || path.join(root, 'resources/llatia/LLATIA.Desktop'));
let child;
const client = new BackendClient(executable, () => {}, () => {}, {
  LLATIA_DATA_ROOT: path.join(data, 'storage'),
  LLATIA_AGENT_HOME: path.join(data, 'agent'),
});
(async () => {
  try {
    await client.start();
    child = client.child;
    for (const method of ['model.catalog', 'gateway.status', 'computer.get']) {
      await client.invoke(method, {});
      console.log(`${method}: passed`);
    }
  } finally {
    await client.stop();
    fs.rmSync(data, { recursive: true, force: true });
    if (child && (child.exitCode !== 0 || child.signalCode))
      throw new Error(`Backend did not stop cleanly: ${child.exitCode} / ${child.signalCode}`);
    if (child) console.log("graceful shutdown: passed");
  }
})().catch(error => { console.error(error.message); process.exitCode = 1; });
