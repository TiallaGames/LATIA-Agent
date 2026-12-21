import fs from 'node:fs/promises'
import path from 'node:path'
import { spawn } from 'node:child_process'
import { fileURLToPath } from 'node:url'
import { DATA_DIR, WORKSPACE_ROOT, readJson, writeJsonAtomic } from './lib.js'
import { withFileLock } from './lock.js'

const endpoint = path.join(DATA_DIR, 'outputs', 'ui.json')
const executable = fileURLToPath(new URL('../bin/agentos-local.js', import.meta.url))
export async function openReview({ openBrowser = true } = {}) {
  return withFileLock(`${endpoint}.launch`, async () => {
    async function live() {
      const saved = await readJson(endpoint, null)
      if (!saved || !/^http:\/\/127\.0\.0\.1:\d+\/$/.test(saved.url)) return null
      try {
        const response = await fetch(`${saved.url}api/health`, { signal: AbortSignal.timeout(800) })
        const health = await response.json()
        return health.instanceId === saved.instanceId && health.workspaceRoot === WORKSPACE_ROOT ? saved : null
      } catch { return null }
    }
    let saved = await live()
    if (!saved) {
      const child = spawn(process.execPath, [executable, 'ui', '--port', '0', '--workspace', WORKSPACE_ROOT], {
        cwd: WORKSPACE_ROOT, detached: true, windowsHide: true, stdio: 'ignore',
        env: { ...process.env, AGENTOS_WORKSPACE_ROOT: WORKSPACE_ROOT, AGENTOS_DATA_DIR: DATA_DIR },
      })
      let error
      child.on('error', (e) => { error = e })
      child.unref()
      for (let i = 0; i < 40 && !saved && !error; i++) {
        await new Promise((resolve) => setTimeout(resolve, 100))
        saved = await live()
      }
      if (!saved) throw error || new Error('AgentOS 审核界面没有启动')
    }
    if (openBrowser) {
      const [command, args] = process.platform === 'win32'
        ? ['rundll32.exe', ['url.dll,FileProtocolHandler', saved.url]]
        : process.platform === 'darwin' ? ['open', [saved.url]] : ['xdg-open', [saved.url]]
      await new Promise((resolve, reject) => {
        const child = spawn(command, args, { detached: true, windowsHide: true, stdio: 'ignore' })
        child.once('error', reject)
        child.once('spawn', () => { child.unref(); resolve() })
      })
    }
    return { url: saved.url }
  })
}

export async function publishReviewEndpoint(server, instanceId) {
  const info = { pid: process.pid, instanceId, url: `http://127.0.0.1:${server.address().port}/` }
  await writeJsonAtomic(endpoint, info)
  server.once('close', async () => {
    const saved = await readJson(endpoint, null).catch(() => null)
    if (saved?.instanceId === instanceId) await fs.rm(endpoint, { force: true }).catch(() => {})
  })
}
