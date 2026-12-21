import fs from 'node:fs/promises';
import path from 'node:path';
import { createReadStream } from 'node:fs';
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';

const root=process.cwd();
const release=process.env.LLATIA_COMPONENT_RELEASE??'0.1.0-windows-x64-20261220-1';
const build='20261220-components-1',version='0.1.0';
const folder=path.join(root,'release/components');await fs.mkdir(folder,{recursive:true});
const hash=async file=>{const h=createHash('sha256');for await(const b of createReadStream(file))h.update(b);return h.digest('hex');};
const manifest={schema:1,release,components:{}};
const cuda=f=>/(?:^|\/)(?:cublas[^/]*|cudart[^/]*|ggml-cuda)\.dll$/i.test(f);
function keep(file){
  if(/\.(?:pdb|dbg)$/i.test(file)||file.includes('/runtimes/win-x64/native/')||/\.playwright\/node\/(?:linux-|darwin-|win32_arm64)/.test(file))return false;
  if(file.includes('/llama-server/')&&((file.endsWith('.exe')&&!file.endsWith('/llama-server.exe'))||/llama-(?:.*bench.*|cli|completion|fit-params|perplexity|quantize)-impl\.dll$/.test(file)))return false;
  return true;
}
const all=[];
async function walk(dir,prefix){for(const e of await fs.readdir(dir,{withFileTypes:true})){const f=path.join(dir,e.name),rel=prefix+'/'+e.name;if(e.isSymbolicLink())throw Error('Runtime source links are not allowed: '+f);if(e.isDirectory())await walk(f,rel);else if(keep(rel))all.push(rel);}}
for(const prefix of ['llatia','shadowdesk','bin/mpv','mingit'])await walk(path.join(root,'resources',prefix),prefix);
const definitions=[
  ['agent-core','Agent Core','llatia/LLATIA.Desktop.exe',f=>f.startsWith('llatia/')&&!cuda(f)],
  ['local-ai-cuda','NVIDIA GPU Runtime','llatia/llama-server/llama-server.exe',f=>f.startsWith('llatia/llama-server/')],
  ['desktop-control','Desktop Control','shadowdesk/ShadowDesk.exe',f=>f.startsWith('shadowdesk/')],
  ['media','Media Player','bin/mpv/mpv.exe',f=>f.startsWith('bin/mpv/')],
  ['git','Git','mingit/cmd/git.exe',f=>f.startsWith('mingit/')]
];
for(const [id,name,entry,select]of definitions){
  const files=all.filter(select).sort();if(!files.includes(entry))throw Error('Component entry is missing: '+entry);
  const filename=`LATIA Agent ${version} Windows x64 ${name}.zip`,archive=path.join(folder,filename),list=path.join(folder,id+'.files');
  await fs.writeFile(list,files.join('\n')+'\n');await fs.rm(archive,{force:true});
  const result=spawnSync('tar',['-a','-cf',archive,'-T',list],{cwd:path.join(root,'resources'),stdio:'inherit',windowsHide:true});
  if(result.status!==0)throw Error('Component archive failed: '+id);
  const index={};for(const file of files){const full=path.join(root,'resources',file);index[file]={bytes:(await fs.stat(full)).size,sha256:await hash(full)};}
  manifest.components[id]={name,url:`https://tialla.org/assets/downloads/llatia/${version}/${build}/${encodeURIComponent(filename)}`,bytes:(await fs.stat(archive)).size,sha256:await hash(archive),files:index,entry};
  console.log(JSON.stringify({id,filename,bytes:manifest.components[id].bytes,files:files.length}));
}
await fs.writeFile(path.join(root,'resources/runtime-components.json'),JSON.stringify(manifest));
console.log('Pinned component index written to resources/runtime-components.json');
