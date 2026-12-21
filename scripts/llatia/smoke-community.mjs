import { _electron } from 'playwright';
import fs from 'node:fs/promises';
import path from 'node:path';
import os from 'node:os';
import { fileURLToPath } from 'node:url';
import { createRequire } from 'node:module';
import { createServer } from 'node:http';
import assert from 'node:assert/strict';

const root=path.resolve(path.dirname(fileURLToPath(import.meta.url)),'../..');
const data=await fs.mkdtemp(path.join(os.tmpdir(),'latia-community-ui-'));
const require=createRequire(import.meta.url);
const english=process.env.COMMUNITY_LOCALE==='en';
const titles=english?['Local AI','Agent context and memory','TIALLA account']:['本地 AI','Agent 上下文与记忆','TIALLA 账号'];
const {CURRENT_DISCLAIMER_VERSION}=require(path.join(root,'dist/main/shared/disclaimer.js'));
await fs.writeFile(path.join(data,'app-settings.json'),JSON.stringify({disclaimerAcceptedVersion:CURRENT_DISCLAIMER_VERSION,launchAtLogin:false,petVisible:false,language:english?'en':'zh-CN'}));
const server=createServer(async(req,res)=>{
  let raw='';for await(const chunk of req)raw+=chunk;
  res.setHeader('Content-Type','application/json');
  if(req.url.endsWith('/models'))return res.end(JSON.stringify({data:[{id:'custom-model'}]}));
  const request=JSON.parse(raw),message={role:'assistant',content:process.env.COMMUNITY_SHOWCASE ? 'Of course. Tell me what you want to work on today. We can explore an idea, plan your next steps, or work with files in your workspace.' : 'Community workspace connected.'};
  if(request.stream){res.setHeader('Content-Type','text/event-stream');res.write('data: '+JSON.stringify({id:'fixture',model:'custom-model',choices:[{index:0,delta:message,finish_reason:null}]})+'\n\n');res.end('data: '+JSON.stringify({id:'fixture',model:'custom-model',choices:[{index:0,delta:{},finish_reason:'stop'}]})+'\n\ndata: [DONE]\n\n');}
  else res.end(JSON.stringify({id:'fixture',choices:[{index:0,message,finish_reason:'stop'}]}));
});
await new Promise(resolve=>server.listen(0,'127.0.0.1',resolve));
const env={...process.env,LLATIA_USER_DATA_DIR:data};delete env.ELECTRON_RUN_AS_NODE;delete env.LLATIA_AGENT_HOME;delete env.LLATIA_DATA_ROOT;
let application;
try{
  application=await _electron.launch({executablePath:require('electron'),args:[root],cwd:root,env,timeout:45000});
  assert.deepEqual(await application.evaluate(()=>({agent:process.env.LLATIA_AGENT_HOME,storage:process.env.LLATIA_DATA_ROOT})),{agent:path.join(data,'agent'),storage:path.join(data,'storage')});
  let main;
  for(let i=0;i<160;i++){
    main=application.windows().find(window=>window.url().includes('/renderer/react/index.html'));
    if(main)break;await new Promise(resolve=>setTimeout(resolve,250));
  }
  assert.ok(main,'Original workspace window must open');main.setDefaultTimeout(30000);
  await main.waitForFunction(()=>Boolean(window.llatia&&window.settings));
  assert.equal(await main.evaluate(()=>typeof window.llatia.devices),'undefined','Commercial device bridge must not be exposed');
  if(!await main.getByRole('button',{name:'LATIA Agent',exact:true}).isVisible())await main.getByRole('button',{name:/设置|Settings/}).first().click();
  for(const title of titles){
    await main.getByRole('button',{name:title,exact:true}).click();await main.getByRole('heading',{name:title,exact:true}).waitFor();
    await main.waitForFunction(()=>!document.querySelector('.llatia-settings-panel .ant-spin'));
    assert.equal(await main.locator('.llatia-settings-panel .ant-alert-error').count(),0,title+' must load');
  }
  const account=await main.evaluate(()=>window.llatia.invoke('account.state'));
  assert.equal(account.status,'signedOut');
  await main.evaluate(async port=>{
    const profile=await window.llatia.invoke('endpoints.save',{id:'custom-model',name:'My API',baseUrl:'http://127.0.0.1:'+port+'/v1',model:'custom-model',apiKey:'fixture-only',makeDefault:true,discoverModels:false,secretAction:'replace'});
    await window.llatia.invoke('endpoints.activate',{id:profile.id});await window.llatia.useAsDefault();
  },server.address().port);
  await main.getByRole('button',{name:english?'Back to workspace':'返回工作区',exact:true}).click();
  assert.equal(await main.getByRole('button',{name:'在线设备',exact:true}).count(),0);
  await main.getByText('Chat',{exact:true}).first().click();
  await main.getByRole('button',{name:/新建任务|新建对话|New task|New conversation/i}).first().click();
  const composer=main.locator('textarea:visible').first();await composer.fill(process.env.COMMUNITY_SHOWCASE ? 'Hi LATIA, can you help me plan my day?' : 'Verify the Community workspace.');await composer.press('Enter');
  await main.getByText(process.env.COMMUNITY_SHOWCASE ? 'Of course. Tell me what you want to work on today. We can explore an idea, plan your next steps, or work with files in your workspace.' : 'Community workspace connected.',{exact:true}).first().waitFor({timeout:45000});
  if(english)assert.ok(!/\p{Script=Han}/u.test(await main.locator('body').innerText()),'English showcase must not contain untranslated Chinese controls');
  if(process.env.COMMUNITY_SCREENSHOT){await fs.mkdir(path.dirname(process.env.COMMUNITY_SCREENSHOT),{recursive:true});await main.screenshot({path:process.env.COMMUNITY_SCREENSHOT});}
  if(process.env.COMMUNITY_SHOWCASE_DIR){
    await fs.mkdir(process.env.COMMUNITY_SHOWCASE_DIR,{recursive:true});
    await main.getByRole('button',{name:/设置|Settings/}).first().click();
    for(const [title,file] of [[titles[0],'local-ai.png'],[titles[1],'memory.png']]){
      await main.getByRole('button',{name:title,exact:true}).click();
      await main.getByRole('heading',{name:title,exact:true}).waitFor();
      await main.waitForFunction(()=>!document.querySelector('.llatia-settings-panel .ant-spin'));
      if(english)assert.ok(!/\p{Script=Han}/u.test(await main.locator('body').innerText()),'English settings showcase must not contain untranslated Chinese controls');
      await main.screenshot({path:path.join(process.env.COMMUNITY_SHOWCASE_DIR,file)});
    }
  }
  console.log(JSON.stringify({originalWorkspaceUi:true,localAiPanel:true,contextMemoryPanel:true,optionalAccount:true,chatWithoutSignIn:true,commercialDeviceBridge:false}));
}finally{
  if(application)await application.close();server.closeAllConnections();await new Promise(resolve=>server.close(resolve));
  await fs.rm(data,{recursive:true,force:true});
}
