import fs from 'node:fs/promises'
import path from 'node:path'

export async function withFileLock(file, action) {
  const lock = `${file}.lock`
  await fs.mkdir(path.dirname(file), { recursive: true })
  const deadline = Date.now() + 30000
  while (true) {
    try {
      await fs.mkdir(lock)
      await fs.writeFile(path.join(lock, 'owner'), String(process.pid))
      break
    } catch (error) {
      if (error.code !== 'EEXIST') throw error
      const owner = Number(await fs.readFile(path.join(lock, 'owner'), 'utf8').catch(() => '0'))
      if (owner > 0) {
        try { process.kill(owner, 0) } catch (error) {
          if (error.code === 'ESRCH') {
            await fs.rm(lock, { recursive: true, force: true })
            continue
          }
        }
      }
      if (Date.now() >= deadline) throw new Error('AgentOS 数据正在更新，请稍后重试')
      await new Promise((resolve) => setTimeout(resolve, 30))
    }
  }
  try { return await action() } finally { await fs.rm(lock, { recursive: true, force: true }) }
}
