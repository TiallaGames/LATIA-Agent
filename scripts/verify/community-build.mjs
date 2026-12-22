import assert from 'node:assert/strict';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '../..');
const require = createRequire(import.meta.url);
const backend = path.join(root, 'resources/llatia');
const suffix = process.platform === 'win32' ? '.exe' : '';
const required = ['dist/main/main/index.js', 'dist/preload/preload/index.js', 'dist/renderer/react/index.html',
  'dist/cli/index.js', `resources/llatia/LLATIA.Desktop${suffix}`, 'resources/llatia/LLATIA.Agent.dll',
  'resources/llatia/LLATIA.Core.dll', `resources/llatia/PluginHost/LLATIA.PluginHost${suffix}`];
for (const file of required) assert.ok(fs.statSync(path.join(root, file)).size > 0, `Missing build artifact: ${file}`);
assert.ok(fs.statSync(require('electron')).size > 0, 'Electron runtime must be prepared before the first launch');
assert.equal(fs.realpathSync(path.join(root, 'node_modules')), path.join(fs.realpathSync(root), 'node_modules'), 'Validation must use this checkout’s own dependency installation');
for (const file of fs.readdirSync(backend)) assert.doesNotMatch(file, /^LLamaSharp(?:\.|$)/i);
const dependencies = JSON.parse(fs.readFileSync(path.join(backend, 'LLATIA.Desktop.deps.json'), 'utf8'));
assert.ok(Object.keys(dependencies.libraries).every(name => !/^llamasharp\//i.test(name)), 'Backend must not link LLamaSharp');
let projects = 0;
function inspect(directory) {
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    if (entry.name === 'bin' || entry.name === 'obj' || entry.name.startsWith('.')) continue;
    const file = path.join(directory, entry.name);
    if (entry.isDirectory()) inspect(file);
    else if (entry.name.endsWith('.csproj')) {
      projects++;
      const xml = fs.readFileSync(file, 'utf8');
      for (const match of xml.matchAll(/<ProjectReference\s+Include="([^"]+)"/g)) {
        const reference = path.resolve(path.dirname(file), match[1].replaceAll('\\', '/'));
        const relative = path.relative(root, reference);
        assert.ok(!relative.startsWith('..') && !path.isAbsolute(relative), `External project reference in ${file}`);
        assert.ok(fs.existsSync(reference), `Missing referenced source: ${reference}`);
      }
    }
  }
}
inspect(path.join(root, 'backend/llatia'));
console.log(JSON.stringify({ ok: true, projects, artifacts: required, externalSourceProjects: false, linkedLlamaSharp: false }));
