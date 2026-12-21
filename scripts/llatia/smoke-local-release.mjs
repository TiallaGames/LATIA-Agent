import assert from 'node:assert/strict';
import fs from 'node:fs/promises';
import os from 'node:os';
import path from 'node:path';
import { randomBytes } from 'node:crypto';
import { spawn, execFileSync } from 'node:child_process';

const executable = path.resolve(process.env.LLATIA_BACKEND_EXECUTABLE ?? 'release/win-unpacked/resources/llatia/LLATIA.Desktop.exe');
const model = process.env.LLATIA_TEST_GGUF;
assert.ok(model, 'Set LLATIA_TEST_GGUF to an existing model. Model weights are never downloaded.');
const data = await fs.mkdtemp(path.join(os.tmpdir(), 'latia-local-release-'));
const readyFile = path.join(data, 'ready.json');
const token = randomBytes(32).toString('hex');
const env = {...process.env, LLATIA_AGENT_HOME:path.join(data,'agent'), LLATIA_DATA_ROOT:path.join(data,'storage'), LLATIA_WORKSPACE_TOKEN:token, LLATIA_WORKSPACE_READY_FILE:readyFile, LLATIA_WORKSPACE_PARENT:String(process.pid)};
delete env.LLATIA_LLAMA_SERVER_EXECUTABLE;
const child = spawn(executable, ['--workspace-backend'], {cwd:path.dirname(executable),env,windowsHide:true,stdio:'ignore'});
const delay = ms => new Promise(resolve => setTimeout(resolve,ms));
let origin;
const rpc = async (method,params={}) => {
  const r = await fetch(origin+'/rpc', {method:'POST',headers:{Authorization:'Bearer '+token,'Content-Type':'application/json'},body:JSON.stringify({method,params}),signal:AbortSignal.timeout(300000)});
  const j = await r.json();
  assert.ok(r.ok&&!j.error, j.error ?? `RPC ${r.status}`);
  return j.result;
};
try {
  for(let n=0;n<200;n++){
    if(child.exitCode!==null)throw Error('Backend exited before becoming ready.');
    try {const ready=JSON.parse(await fs.readFile(readyFile,'utf8'));assert.equal(ready.pid,child.pid);origin='http://127.0.0.1:'+ready.port;break;}catch{await delay(250);}
  }
  assert.ok(origin,'Backend must become ready.');
  assert.equal((await fetch(origin+'/health')).status,401);
  const found=await rpc('model.local.discover',{directories:[path.dirname(model)]});
  assert.ok(found.models.some(item=>path.resolve(item.path)===path.resolve(model)));
  for(const gpuLayers of [0,1]){
    const start=Date.now();
    const status=await rpc('model.local.load',{path:model,context:32768,gpuLayers,flashAttention:true});
    assert.equal(path.resolve(status.path),path.resolve(model));
    assert.equal(status.gpuLayers,gpuLayers,'Requested GPU settings must survive loading.');
    assert.equal(path.resolve(status.llamaServerPath),path.join(path.dirname(executable),'llama-server/llama-server.exe'));
    // Inspect only this isolated backend's own inference child; never read user credentials.
    const processes=JSON.parse(execFileSync('powershell.exe',['-NoProfile','-NonInteractive','-Command',`Get-CimInstance Win32_Process -Filter "ParentProcessId = ${child.pid}" | Where-Object Name -eq 'llama-server.exe' | Select-Object ExecutablePath,CommandLine | ConvertTo-Json -Compress`],{encoding:'utf8',windowsHide:true}));
    const server=Array.isArray(processes)?processes[0]:processes;
    assert.equal(path.resolve(server.ExecutablePath),path.resolve(status.llamaServerPath));
    const arg = name => {const m=server.CommandLine.match(new RegExp('--'+name+'\\s+(?:"([^"]+)"|(\\S+))'));assert.ok(m,`Missing ${name}`);return m[1]??m[2];};
    const keyFile=path.resolve(arg('api-key-file'));
    assert.equal((await fs.realpath(path.dirname(keyFile))).toLowerCase(),(await fs.realpath(os.tmpdir())).toLowerCase());
    assert.ok(path.basename(keyFile).startsWith('latia-model-'));
    const key=await fs.readFile(keyFile,'utf8');
    const url='http://127.0.0.1:'+Number(arg('port'));
    assert.equal((await fetch(url+'/completion',{method:'POST',headers:{'Content-Type':'application/json'},body:'{}'})).status,401);
    const response=await fetch(url+'/completion',{method:'POST',headers:{Authorization:'Bearer '+key,'Content-Type':'application/json'},body:JSON.stringify({prompt:'The capital of France is',n_predict:8,temperature:0,stream:false}),signal:AbortSignal.timeout(180000)});
    assert.equal(response.status,200);
    const answer=await response.json();
    assert.ok(answer.content?.trim(),'Real inference must return text.');
    console.log(JSON.stringify({mode:gpuLayers?'GPU offload':'CPU',loadAndInferenceMs:Date.now()-start,generatedTokens:answer.tokens_predicted,text:answer.content}));
    await rpc('model.local.unload');
  }
  console.log('PASS packaged C# backend: real local GGUF discovery, CPU/GPU loading, authenticated inference and unload.');
} finally {
  if(child.exitCode===null){child.kill();await Promise.race([new Promise(resolve=>child.once('exit',resolve)),delay(5000)]);}
  assert.ok(data.startsWith(path.join(os.tmpdir(),'latia-local-release-')));
  await fs.rm(data,{recursive:true,force:true,maxRetries:3});
}
