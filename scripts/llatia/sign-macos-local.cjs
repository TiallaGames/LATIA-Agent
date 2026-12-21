// A private, app-specific build keychain. Does not unlock the login keychain
// or change system certificate trust. Existing user credentials stay untouched.
const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { spawnSync } = require('node:child_process');
const { createRequire } = require('node:module');

function command(program, args, input) {
  const result = spawnSync(program, args, { input, encoding: 'utf8', stdio: ['pipe', 'pipe', 'pipe'] });
  if (result.error || result.status !== 0) throw new Error('Local signing command failed; no credentials were logged.');
  return result.stdout;
}
function privateFile(file) {
  const info = fs.lstatSync(file);
  if (!info.isFile() || info.uid !== process.getuid() || (info.mode & 0o077))
    throw new Error('Local signing files must be regular files owned by this user with mode 0600.');
}
module.exports = async function sign(options) {
  const directory = path.join(os.homedir(), '.local/share/TIALLA/CodeSigning');
  const metadata = path.join(directory, 'local-identity.json');
  privateFile(metadata);
  const identity = JSON.parse(fs.readFileSync(metadata, 'utf8'));
  if (!/^[A-F0-9]{40}$/.test(identity.sha1) || identity.keychain !== path.join(directory, 'llatia-local-signing.keychain-db')
      || identity.passwordFile !== path.join(directory, 'build-keychain.pass')) throw new Error('Invalid local signing identity.');
  privateFile(identity.keychain); privateFile(identity.passwordFile);
  const password = fs.readFileSync(identity.passwordFile, 'utf8');
  if (!/^[a-f0-9]{64}$/.test(password)) throw new Error('Invalid build keychain credential.');
  const search = command('/usr/bin/security', ['list-keychains', '-d', 'user'])
    .split(/\r?\n/).map(line => line.trim()).filter(Boolean).map(line => JSON.parse(line));
  const builder = createRequire(require.resolve('electron-builder/package.json'));
  const library = createRequire(builder.resolve('app-builder-lib/package.json'));
  const { signAsync } = library('@electron/osx-sign');
  try {
    // Use stdin so the build keychain credential never appears in process arguments.
    command('/usr/bin/security', ['-i'], `unlock-keychain -p "${password}" "${identity.keychain}"\n`);
    command('/usr/bin/security', ['list-keychains', '-d', 'user', '-s', ...search, identity.keychain]);
    await signAsync({ ...options, identity: identity.sha1, keychain: identity.keychain,
      identityValidation: false, preAutoEntitlements: false, preEmbedProvisioningProfile: false,
      optionsForFile: file => ({ ...options.optionsForFile?.(file), timestamp: 'none' }),
      strictVerify: true });
    command('/usr/bin/codesign', ['--verify', '--deep', '--strict', options.app]);
    command('/usr/bin/codesign', ['--verify', '--strict', `-R=certificate leaf = H"${identity.sha1}"`, options.app]);
  } finally {
    command('/usr/bin/security', ['list-keychains', '-d', 'user', '-s', ...search]);
    command('/usr/bin/security', ['lock-keychain', identity.keychain]);
  }
};
