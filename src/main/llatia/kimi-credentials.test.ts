import { afterEach, expect, it, vi } from 'vitest';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
vi.mock('../settings/model-settings',()=>({loadModelSettings:()=>({modelProfiles:[]}),saveModelProfile:vi.fn()}));
import { syncKimiProfileCredential } from './kimi-credentials';
afterEach(()=>vi.unstubAllEnvs());
it('leaves matching credentials untouched on repeated synchronization',()=>{
 const dir=fs.mkdtempSync(path.join(os.tmpdir(),'llatia-env-test-'));vi.stubEnv('LLATIA_AGENT_HOME',dir);
 const profile={provider:'OpenAI',baseUrl:'https://api.kimi.com/coding/v1',apiKey:'synthetic-test-key',model:'kimi-for-coding'};
 try{
  syncKimiProfileCredential(profile);
  const file=path.join(dir,'.env');
  fs.utimesSync(file,new Date(1000),new Date(1000));
  syncKimiProfileCredential(profile);
  expect(fs.statSync(file).mtimeMs).toBe(1000);
  expect(fs.readFileSync(file,'utf8')).toContain('synthetic-test-key');
 }finally{fs.rmSync(dir,{recursive:true,force:true});}
});
