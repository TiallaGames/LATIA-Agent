import { randomUUID } from 'node:crypto'
import fs from 'node:fs/promises'
import path from 'node:path'
import {
  DATA_DIR, existingWorkspacePath, hashFile, now, relativeWorkspace,
  requiredString, safeId, writeJsonAtomic,
} from './lib.js'

async function fetchReadOnly(url) {
  const parsed = new URL(url)
  if (!['http:', 'https:'].includes(parsed.protocol)) throw new Error('只允许 HTTP 或 HTTPS URL')
  const controller = new AbortController()
  const timeout = setTimeout(() => controller.abort(), 15000)
  try {
    const response = await fetch(parsed, {
      method: 'GET', redirect: 'follow', signal: controller.signal,
      headers: { Accept: 'application/json, text/plain;q=0.9', 'User-Agent': 'AgentOS-Receipt/0.1' },
    })
    const reader = response.body?.getReader()
    const chunks = []
    let size = 0
    if (reader) {
      while (true) {
        const { done, value } = await reader.read()
        if (done) break
        size += value.byteLength
        if (size > 1024 * 1024) {
          await reader.cancel()
          throw new Error('HTTP 响应超过 1 MB 安全上限')
        }
        chunks.push(value)
      }
    }
    const body = Buffer.concat(chunks.map((chunk) => Buffer.from(chunk))).toString('utf8')
    return { status: response.status, url: response.url, body }
  } finally {
    clearTimeout(timeout)
  }
}

function jsonAtPath(value, jsonPath) {
  if (!jsonPath) return value
  return jsonPath.split('.').reduce((current, key) => {
    if (current === null || current === undefined) return undefined
    if (Array.isArray(current) && /^\d+$/.test(key)) return current[Number(key)]
    return current[key]
  }, value)
}

async function checkAssertion(assertion, index) {
  const type = assertion.type
  const base = { index: index + 1, type, pass: false }
  if (type === 'file_exists') {
    const requested = requiredString(assertion.path, `断言 ${index + 1} 的路径`, 1000)
    const expected = assertion.expected === undefined ? true : Boolean(assertion.expected)
    let actual = false
    let detail = '文件不存在'
    try {
      const file = await existingWorkspacePath(requested)
      actual = (await fs.stat(file)).isFile()
      detail = relativeWorkspace(file)
    } catch (error) {
      if (error.code !== 'ENOENT') throw error
    }
    return { ...base, path: requested, expected: expected, actual, pass: actual === expected, evidence: detail }
  }
  if (type === 'file_contains') {
    const file = await existingWorkspacePath(requiredString(assertion.path, `断言 ${index + 1} 的路径`, 1000))
    const stat = await fs.stat(file)
    if (stat.size > 10 * 1024 * 1024) throw new Error('file_contains 当前最多读取 10 MB 文件')
    const expected = requiredString(assertion.text, `断言 ${index + 1} 的文本`, 10000)
    const content = await fs.readFile(file, 'utf8')
    const pass = content.includes(expected)
    return { ...base, path: relativeWorkspace(file), expected, actual: pass ? '找到指定文本' : '未找到指定文本', pass, evidence: `读取 ${stat.size} 字节` }
  }
  if (type === 'file_sha256') {
    const file = await existingWorkspacePath(requiredString(assertion.path, `断言 ${index + 1} 的路径`, 1000))
    const expected = requiredString(assertion.sha256, `断言 ${index + 1} 的哈希`, 128).toLowerCase()
    if (!/^[a-f0-9]{64}$/.test(expected)) throw new Error('SHA-256 必须是 64 位十六进制字符串')
    const actual = await hashFile(file)
    return { ...base, path: relativeWorkspace(file), expected, actual, pass: actual === expected, evidence: '真实 SHA-256 已重新计算' }
  }
  if (type === 'http_status') {
    const url = requiredString(assertion.url, `断言 ${index + 1} 的 URL`, 2000)
    const expected = Number(assertion.expected)
    if (!Number.isInteger(expected) || expected < 100 || expected > 599) throw new Error('HTTP 预期状态必须是有效状态码')
    const response = await fetchReadOnly(url)
    return { ...base, url, expected, actual: response.status, pass: response.status === expected, evidence: `GET ${response.url}` }
  }
  if (type === 'http_json_equals') {
    const url = requiredString(assertion.url, `断言 ${index + 1} 的 URL`, 2000)
    if (!Object.hasOwn(assertion, 'expected')) throw new Error('http_json_equals 必须提供 expected')
    const response = await fetchReadOnly(url)
    let data
    try {
      data = JSON.parse(response.body)
    } catch {
      throw new Error(`HTTP ${response.status} 没有返回有效 JSON`)
    }
    const actual = jsonAtPath(data, assertion.jsonPath || '')
    return {
      ...base, url, jsonPath: assertion.jsonPath || '', expected: assertion.expected,
      actual: actual === undefined ? '<路径不存在>' : actual,
      pass: JSON.stringify(actual) === JSON.stringify(assertion.expected),
      evidence: `GET ${response.url} · HTTP ${response.status}`,
    }
  }
  throw new Error(`不支持的断言类型：${type}`)
}

export async function receiptVerify(args) {
  const object = requiredString(args.object, '验证对象', 1000)
  if (!Array.isArray(args.assertions) || !args.assertions.length || args.assertions.length > 30) {
    throw new Error('assertions 必须包含 1 到 30 项断言')
  }
  const assertions = []
  for (const [index, assertion] of args.assertions.entries()) {
    try {
      assertions.push(await checkAssertion(assertion, index))
    } catch (error) {
      assertions.push({ index: index + 1, type: assertion.type || 'unknown', pass: false, actual: '检查失败', evidence: error.message })
    }
  }
  const passed = assertions.filter((assertion) => assertion.pass).length
  const verdict = passed === assertions.length ? 'confirmed' : passed > 0 ? 'partially_completed' : 'needs_attention'
  const id = safeId(`RCP-${Date.now()}-${randomUUID().slice(0, 8)}`)
  const report = {
    schema: 'agentreceipt.v1', id, object,
    intent: typeof args.intent === 'string' ? args.intent.slice(0, 3000) : '',
    checkedAt: now(), verdict, passed, total: assertions.length, assertions,
    note: '只执行读取与哈希计算；未重放任何写操作。通过仅表示所列断言成立。',
  }
  const file = path.join(DATA_DIR, 'receipts', `${id}.json`)
  await writeJsonAtomic(file, report)
  return { ...report, receiptPath: relativeWorkspace(file) }
}
