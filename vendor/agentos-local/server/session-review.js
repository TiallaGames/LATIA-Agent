import path from 'node:path'
import { DATA_DIR, hashText, readJson, writeJsonAtomic, now } from './lib.js'
import { withFileLock } from './lock.js'

const file = path.join(DATA_DIR, 'outputs', 'sessions.json')
export function sessionKey(sessionId) { return hashText(String(sessionId)).slice(0, 32) }

export async function updateSession(sessionId, action) {
  if (typeof sessionId !== 'string' || !sessionId || sessionId.length > 200) throw new Error('缺少有效会话标识')
  return withFileLock(file, async () => {
    const data = await readJson(file, { sessions: {} })
    const key = sessionKey(sessionId)
    const result = await action(data.sessions[key] || {})
    data.sessions[key] = { ...result.state, updatedAt: now() }
    const entries = Object.entries(data.sessions).sort((a, b) => b[1].updatedAt.localeCompare(a[1].updatedAt)).slice(0, 200)
    data.sessions = Object.fromEntries(entries)
    await writeJsonAtomic(file, data)
    return result.value
  })
}

export async function recordSessionReview(args, result) {
  if (!args.sessionId || !args.turnId || result.rejected.length) return
  await updateSession(args.sessionId, (state) => ({
    state: { ...(state.turnId === args.turnId ? state : {}), turnId: args.turnId, completedAt: now(), recordedCount: result.recorded.length },
    value: true,
  }))
}
