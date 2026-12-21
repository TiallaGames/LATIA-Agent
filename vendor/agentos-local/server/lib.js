import { spawn } from 'node:child_process'
import { createHash, randomUUID } from 'node:crypto'
import fs from 'node:fs/promises'
import path from 'node:path'
import { realpathSync } from 'node:fs'

function canonicalPath(input) {
  let current = path.resolve(input)
  const suffix = []
  while (true) {
    try { return path.join(realpathSync.native(current), ...suffix) } catch (error) {
      if (error.code !== 'ENOENT') throw error
      const parent = path.dirname(current)
      if (parent === current) throw error
      suffix.unshift(path.basename(current))
      current = parent
    }
  }
}
export const WORKSPACE_ROOT = canonicalPath(process.env.AGENTOS_WORKSPACE_ROOT || process.cwd())
export const DATA_DIR = canonicalPath(process.env.AGENTOS_DATA_DIR || path.join(WORKSPACE_ROOT, '.agentos'))
export const PYTHON = process.env.AGENTOS_PYTHON || (process.platform === 'win32' ? 'python' : 'python3')
export const now = () => new Date().toISOString()

function ensureInside(root, candidate) {
  const relative = path.relative(root, candidate)
  if (relative.startsWith('..') || path.isAbsolute(relative)) {
    throw new Error(`Path must stay inside workspace: ${root}`)
  }
}

export function resolveWorkspaceIn(root, input = '.') {
  if (typeof input !== 'string' || !input.trim()) throw new Error('Path must be a non-empty string')
  const candidate = path.resolve(root, input)
  ensureInside(root, candidate)
  return candidate
}

export function resolveWorkspace(input = '.') {
  return resolveWorkspaceIn(WORKSPACE_ROOT, input)
}

export async function existingWorkspacePathIn(root, input = '.') {
  const candidate = resolveWorkspaceIn(root, input)
  const realRoot = await fs.realpath(root)
  const realCandidate = await fs.realpath(candidate)
  ensureInside(realRoot, realCandidate)
  return realCandidate
}

export async function existingWorkspacePath(input = '.') {
  return existingWorkspacePathIn(WORKSPACE_ROOT, input)
}

export function relativeWorkspaceIn(root, input) {
  return path.relative(root, input).replaceAll(path.sep, '/') || '.'
}

export function relativeWorkspace(input) {
  return relativeWorkspaceIn(WORKSPACE_ROOT, input)
}

export function safeId(input, fallback = 'main') {
  const value = String(input || fallback)
  if (!/^[A-Za-z0-9][A-Za-z0-9._-]{0,79}$/.test(value)) {
    throw new Error('ID may only contain letters, digits, dots, underscores, and hyphens (max 80 chars)')
  }
  return value
}

export async function readJson(file, fallback) {
  try {
    return JSON.parse(await fs.readFile(file, 'utf8'))
  } catch (error) {
    if (error.code === 'ENOENT') return fallback
    throw error
  }
}

export async function writeJsonAtomic(file, value) {
  await fs.mkdir(path.dirname(file), { recursive: true })
  const temporary = `${file}.${process.pid}.${randomUUID()}.tmp`
  try {
    await fs.writeFile(temporary, `${JSON.stringify(value, null, 2)}\n`, 'utf8')
    await fs.rename(temporary, file)
  } finally { await fs.rm(temporary, { force: true }).catch(() => {}) }
}

export async function appendJsonl(file, value) {
  await fs.mkdir(path.dirname(file), { recursive: true })
  await fs.appendFile(file, `${JSON.stringify(value)}\n`, 'utf8')
}

export function hashText(text) {
  return createHash('sha256').update(text).digest('hex')
}

export async function hashFile(file) {
  return createHash('sha256').update(await fs.readFile(file)).digest('hex')
}

export function estimateTokens(text) {
  const value = String(text || '')
  const cjk = (value.match(/[\u3400-\u9fff]/g) || []).length
  return Math.ceil(cjk + (value.length - cjk) / 4)
}

export function clipText(text, limit = 6000) {
  const value = String(text || '')
  if (value.length <= limit) return value
  return `... omitted ${value.length - limit} chars ...\n${value.slice(-limit)}`
}

export function requiredString(value, label, maxLength = 20000) {
  if (typeof value !== 'string' || !value.trim()) throw new Error(`${label} cannot be empty`)
  if (value.length > maxLength) throw new Error(`${label} cannot exceed ${maxLength} characters`)
  return value.trim()
}

export function boundedInteger(value, fallback, min, max) {
  const parsed = value === undefined ? fallback : Number(value)
  if (!Number.isInteger(parsed) || parsed < min || parsed > max) {
    throw new Error(`Value must be an integer between ${min} and ${max}`)
  }
  return parsed
}

export function runProcess({ command, args, cwd, timeoutMs = 120000, maxOutput = 6000 }) {
  const startedAt = now()
  const started = performance.now()
  return new Promise((resolve) => {
    let output = ''
    let settled = false
    let timedOut = false
    const child = spawn(command, args, {
      cwd,
      shell: false,
      windowsHide: true,
      env: { ...process.env, NO_COLOR: '1', FORCE_COLOR: '0' },
    })
    const append = (chunk) => {
      output = clipText(output + chunk.toString(), maxOutput)
    }
    child.stdout.on('data', append)
    child.stderr.on('data', append)
    const finish = (result) => {
      if (settled) return
      settled = true
      clearTimeout(timer)
      resolve({
        startedAt,
        durationMs: Math.round(performance.now() - started),
        timedOut,
        output: clipText(output, maxOutput),
        ...result,
      })
    }
    const timer = setTimeout(() => {
      timedOut = true
      child.kill('SIGTERM')
    }, timeoutMs)
    child.on('error', (error) => finish({ success: false, exitCode: null, signal: null, error: error.message }))
    child.on('close', (exitCode, signal) => finish({ success: exitCode === 0 && !timedOut, exitCode, signal }))
  })
}

export function npmProcess(args, cwd, timeoutMs = 120000) {
  if (process.platform === 'win32') {
    const command = process.env.ComSpec || 'C:\\Windows\\System32\\cmd.exe'
    return runProcess({ command, args: ['/d', '/s', '/c', ['npm', ...args].join(' ')], cwd, timeoutMs })
  }
  return runProcess({ command: 'npm', args, cwd, timeoutMs })
}
