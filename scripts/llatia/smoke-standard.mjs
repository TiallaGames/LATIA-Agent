import {_electron} from 'playwright';
import fs from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import assert from 'node:assert/strict';
import {createRequire} from 'node:module';
const root=process.cwd(),require=createRequire(import.meta.url);
const data=process.env.LLATIA_STANDARD_TEST_DATA??path.join(root,'.artifacts/standard-smoke-data');
await fs.mkdir(data,{recursive:true});
const {CURRENT_DISCLAIMER_VERSION}=require(path.join(root,'dist/main/shared/disclaimer.js'));
await fs.writeFile(path.join(data,'app-settings.json'),JSON.stringify({disclaimerAcceptedVersion:CURRENT_DISCLAIMER_VERSION,petVisible:false,launchAtLogin:false,language:'en'}));
const env={...process.env,LLATIA_USER_DATA_DIR:data,LLATIA_AGENT_HOME:path.join(data,'agent'),LLATIA_DATA_ROOT:path.join(data,'storage')};
for(const key of ['LLATIA_BACKEND_EXECUTABLE','LLATIA_LLAMA_SERVER_EXECUTABLE','LLATIA_LLAMA_SERVER_GPU_EXECUTABLE','ELECTRON_RUN_AS_NODE'])delete env[key];
const app=await _electron.launch({executablePath:path.join(root,'release/standard/win-unpacked/LATIA.exe'),args:[],env,timeout:45000});
try{
 let page;for(let n=0;n<160;n++){page=app.windows().find(w=>w.url().includes('/renderer/react/index.html'));if(page)break;await new Promise(r=>setTimeout(r,250));}
 assert.ok(page,'Standard UI must open before the runtime download completes.');
 await page.waitForFunction(()=>Boolean(window.runtimeComponents&&window.llatia));
 console.log('Standard workspace opened; preparing pinned runtime components.');
 const states=await page.evaluate(async()=>{await window.llatia.connect();return window.runtimeComponents.status();});
 assert.equal(states.find(x=>x.id==='agent-core')?.state,'ready');
 const local=await page.evaluate(()=>window.llatia.invoke('model.local.status'));
 assert.equal(local.llamaServerReady,true);assert.ok(local.llamaServerPath.startsWith(path.join(data,'runtime-components')));
 for(const id of ['media','git','desktop-control']){
  const descriptor=JSON.parse(await fs.readFile(path.join(root,'resources/runtime-components.json'),'utf8'));
  for(let n=0;n<600;n++){const r=await fetch(descriptor.components[id].url,{method:'HEAD'});if(Number(r.headers.get('content-length'))===descriptor.components[id].bytes)break;await new Promise(r=>setTimeout(r,1000));}
  await page.evaluate(async id=>window.runtimeComponents.install(id),id);
  console.log('Downloaded and verified optional component: '+id);
 }
 const command=await page.evaluate(async()=>{await window.runtimeComponents.install('local-ai-cuda');return window.runtimeComponents.status();});
 assert.equal(command.find(x=>x.id==='local-ai-cuda')?.state,'ready');
 const index=JSON.parse(await fs.readFile(path.join(root,'resources/runtime-components.json'),'utf8'));
 const component=id=>path.join(data,'runtime-components',index.release,id,index.components[id].entry);
 for(const id of Object.keys(index.components))await fs.access(component(id));
 console.log(JSON.stringify({data,backend:component('agent-core'),gpu:component('local-ai-cuda'),allComponentsVerified:true}));
 await fs.writeFile(path.join(root,'.artifacts/standard-smoke-latest.json'),JSON.stringify({data,backend:component('agent-core'),gpu:component('local-ai-cuda')}));
}finally{await app.close();}
