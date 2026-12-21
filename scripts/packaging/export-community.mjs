import fs from 'node:fs/promises';
import path from 'node:path';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'../..');
const destination=path.resolve(process.argv[2]||'');
if(!process.argv[2]||destination===root||destination.startsWith(root+path.sep))throw Error('Choose an independent, empty Community checkout');
await fs.mkdir(destination,{recursive:true});
if((await fs.readdir(destination)).length)throw Error('Community export requires an empty destination');
const roots=new Set(['src','backend','assets','build','LICENSES','examples','native','packages','prompts','resources','scripts','skills','tools','vendor']);
const files=new Set(['.gitattributes','.gitignore','LICENSE','MODEL_LICENSE.md','THIRD_PARTY_NOTICES.md','LLATIA-DEVELOPMENT.md','package.json','pnpm-lock.yaml','pnpm-workspace.yaml','components.json','electron-builder.yml','electron-builder.mac.yml','vite.config.mts','vitest.config.mts','vitest.plugin-sdk.config.mts','tsconfig.json','tsconfig.main.json','tsconfig.preload.json','tsconfig.renderer.json','tsconfig.sim.json']);
let count=0;
for(const relative of execFileSync('git',['ls-files','-z'],{cwd:root,encoding:'utf8'}).split('\0').filter(Boolean)){
  if(!roots.has(relative.split('/')[0])&&!files.has(relative))continue;
  if(/(?:^|\/)(?:node_modules|dist|release|\.agentos|\.artifacts|\.cache|obj|bin)(?:\/|$)/.test(relative))continue;
  if(/\.(?:gguf|pfx|p12|pem|key|jks|keystore|apk|dmg|exe|zip|tar|gz)$/i.test(relative))continue;
  if(/(?:^|\/)(?:\.env(?:\.[^/]+)?|registrations?|credential-backup)(?:\/|$)/i.test(relative)&&!relative.endsWith('.env.example'))continue;
  if(relative.startsWith('scripts/diagnostics/')||relative.startsWith('scripts/perf/'))continue;
  const source=path.join(root,relative),target=path.join(destination,relative);
  let stat;try{stat=await fs.lstat(source);}catch(e){if(e.code==='ENOENT')continue;throw e;}
  if(!stat.isFile()||stat.isSymbolicLink())throw Error('Unexpected non-source file: '+relative);
  await fs.mkdir(path.dirname(target),{recursive:true});await fs.copyFile(source,target);count++;
}
for(const relative of ['src/plugins/agentos-local','vendor/agentos-local']){
  const source=path.join(root,relative);try{await fs.access(source);}catch{continue;}
  await fs.cp(source,path.join(destination,relative),{recursive:true,filter:source=>!/(?:^|[\\/])(?:node_modules|\.git|\.agentos|test|dist|\.cache)(?:[\\/]|$)/.test(source)});
}
console.log(JSON.stringify({exported:true,files:count,destination,historyCopied:false,serverRepositoriesIncluded:false}));
