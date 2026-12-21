module.exports=async context=>{
  if(context.electronPlatformName!=='win32')return;
  const fs=require('node:fs'),path=require('node:path');
  const file=path.join(context.appOutDir,'resources/runtime-components.json');
  if(fs.existsSync(file)){
    const descriptor=JSON.parse(fs.readFileSync(file,'utf8'));
    descriptor.edition=process.env.LLATIA_RELEASE_EDITION==='standard'?'standard':'offline';
    fs.writeFileSync(file,JSON.stringify(descriptor));
  }
};
