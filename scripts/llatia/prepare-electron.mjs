import { createRequire } from 'node:module';
import { statSync } from 'node:fs';

const require = createRequire(import.meta.url);
if (process.env.ELECTRON_SKIP_BINARY_DOWNLOAD === '1')
  throw Error('Unset ELECTRON_SKIP_BINARY_DOWNLOAD when building or running the desktop app.');
const executable = require('electron');
if (typeof executable !== 'string' || statSync(executable).size === 0)
  throw Error('Electron runtime is unavailable. Reinstall the pinned Electron dependency.');
console.log(`Electron ${require('electron/package.json').version} runtime ready.`);
