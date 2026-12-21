import fs from 'node:fs/promises'
import path from 'node:path'
import os from 'node:os'
import { fileURLToPath } from 'node:url'
import { execFileSync } from 'node:child_process'

export async function installCodex() {
  const source = fileURLToPath(new URL('..', import.meta.url))
  const marketplace = path.join(process.env.CODEX_HOME || path.join(os.homedir(), '.codex'), 'local-marketplaces', 'tialla')
  const target = path.join(marketplace, 'plugins', 'agentos-local')
  await fs.mkdir(path.join(marketplace, '.agents', 'plugins'), { recursive: true })
  await fs.mkdir(target, { recursive: true })
  for (const part of ['bin', 'server', 'skills', 'hooks', 'locales', '.codex-plugin', 'package.json', 'LICENSE', 'README.md']) {
    await fs.cp(path.join(source, part), path.join(target, part), { recursive: true, force: true })
  }
  const write = async (file, data) => fs.writeFile(file, JSON.stringify(data, null, 2) + '\n')
  await write(path.join(target, '.mcp.json'), { mcpServers: { agentos_local: {
    command: process.execPath, args: [path.join(target, 'bin', 'agentos-local.js'), 'mcp', '--profile', 'full'],
  } } })
  const definitions = JSON.parse(await fs.readFile(path.join(target, 'hooks/hooks.json'), 'utf8'))
  const quote = (value) => process.platform === 'win32' ? '"' + value.replaceAll('"', '') + '"' : "'" + value.replaceAll("'", "'\\''") + "'"
  const command = quote(process.execPath) + ' ' + quote(path.join(target, 'hooks/lifecycle.js'))
  for (const groups of Object.values(definitions.hooks)) for (const group of groups) for (const hook of group.hooks) {
    hook.command = command
    hook.commandWindows = command
  }
  await write(path.join(target, 'hooks/hooks.json'), definitions)
  const marketplaceFile = path.join(marketplace, '.agents/plugins/marketplace.json')
  let catalog
  try { catalog = JSON.parse(await fs.readFile(marketplaceFile, 'utf8')) } catch (error) {
    if (error.code !== 'ENOENT') throw error
    catalog = { name: 'tialla-local', interface: { displayName: 'TIALLA Local' }, plugins: [] }
  }
  const entry = { name: 'agentos-local', source: { source: 'local', path: './plugins/agentos-local' },
    category: 'Developer Tools', policy: { installation: 'AVAILABLE', authentication: 'ON_INSTALL' } }
  catalog.plugins = [...catalog.plugins.filter((item) => item.name !== entry.name), entry]
  await write(marketplaceFile, catalog)
  const codex = process.platform === 'win32' ? 'codex.exe' : 'codex'
  execFileSync(codex, ['plugin', 'marketplace', 'add', marketplace, '--json'], { stdio: 'inherit', windowsHide: true })
  execFileSync(codex, ['plugin', 'add', 'agentos-local@' + catalog.name, '--json'], { stdio: 'inherit', windowsHide: true })
  console.log('安装完成。请在 Codex 的 Settings > Hooks 审核本插件的 SessionStart 与 Stop 回调，回调未获信任前宿主不会运行它们。')
}
