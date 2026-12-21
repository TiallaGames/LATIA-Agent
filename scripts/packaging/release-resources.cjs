// Filter packaging inputs rather than deleting source files or local runtimes.
module.exports = async function beforePack(context) {
  if (context.electronPlatformName !== 'win32') return;
  if (context.arch !== 1) throw new Error('Windows release resource filters currently require x64.');
  const resources = context.packager.config.extraResources;
  const fs=require('node:fs'),path=require('node:path');
  const index=path.join(context.packager.projectDir,'resources/runtime-components.json');
  if(fs.existsSync(index))resources.push({from:index,to:'runtime-components.json'});
  const standard=process.env.LLATIA_RELEASE_EDITION==='standard';
  if(standard){
    if(!fs.existsSync(index))throw Error('Build runtime components before packaging the standard edition.');
    context.packager.config.extraResources=resources.filter(item=>typeof item!=='object'||!['llatia','shadowdesk','bin/mpv','mingit'].includes(item.to));
    return;
  }
  const backend = resources.find(item => typeof item === 'object' && item.to === 'llatia');
  if (!backend) throw new Error('Backend packaging resource is missing.');
  backend.filter = [...(backend.filter ?? ['**/*']),
    '!**/*.pdb', '!**/*.dbg', '!**/*.dSYM{,/**/*}',
    '!.playwright/node/linux-*{,/**/*}',
    '!.playwright/node/darwin-*{,/**/*}',
    '!.playwright/node/win32_arm64{,/**/*}',
    '!runtimes/win-x64/native{,/**/*}',
    // Keep all inference DLLs and CPU variants; exclude unused standalone tools.
    '!llama-server/*.exe',
    'llama-server/llama-server.exe',
    '!llama-server/*-bench*.dll',
    '!llama-server/llama-cli-impl.dll',
    '!llama-server/llama-completion-impl.dll',
    '!llama-server/llama-fit-params-impl.dll',
    '!llama-server/llama-perplexity-impl.dll',
    '!llama-server/llama-quantize-impl.dll'
  ];
  for (const item of resources) {
    if (typeof item === 'object' && item !== backend)
      item.filter = [...(item.filter ?? ['**/*']), '!**/*.pdb', '!**/*.dbg'];
  }
};
