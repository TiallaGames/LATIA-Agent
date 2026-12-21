import fs from 'node:fs';
import path from 'node:path';
import assert from 'node:assert/strict';
const root=path.resolve('release/standard');
const file=path.join(root,'LATIA Agent 0.1.0 Windows x64 Standard.exe');
const bytes=fs.statSync(file).size;
assert.ok(bytes<500_000_000,`Standard installer exceeds 500 MB: ${bytes}`);
const resources=path.join(root,'win-unpacked/resources');
for(const folder of ['llatia','shadowdesk','mingit','bin/mpv'])assert.equal(fs.existsSync(path.join(resources,folder)),false,'Standard installer must download '+folder);
const manifest=JSON.parse(fs.readFileSync(path.join(resources,'runtime-components.json'),'utf8'));
assert.equal(manifest.edition,'standard');
for(const id of ['agent-core','local-ai-cuda','desktop-control','media','git']){
 const c=manifest.components[id];assert.ok(c&&c.url.startsWith('https://tialla.org/')&&/^[a-f0-9]{64}$/.test(c.sha256)&&c.files[c.entry]);
}
console.log(JSON.stringify({bytes,decimalMB:Math.round(bytes/1000000),below500MB:true,componentIndex:manifest.release}));
