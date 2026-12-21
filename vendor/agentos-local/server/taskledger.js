import fs from 'node:fs/promises'
import path from 'node:path'
import {
  DATA_DIR, boundedInteger, estimateTokens, existingWorkspacePath, hashFile, now,
  readJson, relativeWorkspace, requiredString, resolveWorkspace, safeId, writeJsonAtomic,
} from './lib.js'

const TASKS_DIR = path.join(DATA_DIR, 'tasks')
const taskFile = (taskId) => path.join(TASKS_DIR, `${safeId(taskId)}.json`)

function stringList(value, label, maxItems = 30) {
  if (value === undefined) return []
  if (!Array.isArray(value) || value.length > maxItems) throw new Error(`${label}必须是最多 ${maxItems} 项的数组`)
  return value.map((item, index) => requiredString(item, `${label}[${index}]`, 4000))
}

async function inspectFile(item) {
  const input = typeof item === 'string' ? { path: item } : item
  if (!input || typeof input !== 'object') throw new Error('文件条目必须是路径或包含 path 的对象')
  const requested = requiredString(input.path, '文件路径', 1000)
  const candidate = resolveWorkspace(requested)
  const note = typeof input.note === 'string' ? input.note.trim().slice(0, 1000) : ''
  try {
    const real = await existingWorkspacePath(requested)
    const stat = await fs.stat(real)
    const result = {
      path: relativeWorkspace(real),
      exists: true,
      kind: stat.isDirectory() ? 'directory' : 'file',
      size: stat.size,
      mtime: stat.mtime.toISOString(),
      note,
    }
    if (stat.isFile() && stat.size <= 100 * 1024 * 1024) result.sha256 = await hashFile(real)
    return result
  } catch (error) {
    if (error.code !== 'ENOENT') throw error
    return { path: relativeWorkspace(candidate), exists: false, note }
  }
}

function taskEvents(state, kind) {
  return (state.events || []).filter((event) => event.kind === kind).map((event) => event.summary)
}

async function buildResume(state, tokenBudget) {
  const files = await Promise.all((state.files || []).map(inspectFile))
  const fileLines = files.map((file) => {
    const previous = (state.files || []).find((item) => item.path === file.path)
    const stale = file.exists && previous?.sha256 && file.sha256 && previous.sha256 !== file.sha256
    const missing = !file.exists
    const status = missing ? '缺失' : stale ? '已变化' : file.sha256 ? '哈希一致' : '未哈希'
    return `- [${status}] ${file.path}${file.note ? ` — ${file.note}` : ''}`
  })
  const staleFiles = files.filter((file) => {
    const previous = (state.files || []).find((item) => item.path === file.path)
    return !file.exists || Boolean(previous?.sha256 && file.sha256 && previous.sha256 !== file.sha256)
  })
  const groups = [
    ['任务', [`# TaskLedger / ${state.taskId}`, `项目：${state.projectPath}`, `检查点：${state.updatedAt}`, `修订：${state.revision}`]],
    ['目标', [state.objective]],
    ['下一步', [state.nextStep]],
    ['文件状态', fileLines.length ? fileLines : ['- 未登记文件']],
    ['关键决定', [...(state.decisions || []), ...taskEvents(state, 'decision')].slice(-8).map((item) => `- ${item}`)],
    ['命令证据', [...(state.commands || []), ...taskEvents(state, 'command')].slice(-8).map((item) => `- ${item}`)],
    ['测试证据', [...(state.tests || []), ...taskEvents(state, 'test')].slice(-8).map((item) => `- ${item}`)],
    ['阻塞与待确认', [...(state.openQuestions || []), ...taskEvents(state, 'blocker')].slice(-6).map((item) => `- ${item}`)],
    ['最近事件', (state.events || []).slice(-5).reverse().map((event) => `- ${event.at} [${event.kind}] ${event.summary}`)],
  ]
  const lines = []
  const essentialGroups = new Set(['任务', '目标', '下一步'])
  let omittedLines = 0
  for (const [title, content] of groups) {
    if (!content.length) continue
    const headerIndex = lines.length
    const header = `## ${title}`
    if (estimateTokens([...lines, header].join('\n')) > tokenBudget) {
      omittedLines += content.length + 1
      continue
    }
    lines.push(header)
    let addedContent = 0
    for (const line of [...content, '']) {
      if (estimateTokens([...lines, line].join('\n')) <= tokenBudget) {
        lines.push(line)
        if (line) addedContent += 1
      } else {
        omittedLines += 1
      }
    }
    if (!addedContent && !essentialGroups.has(title)) {
      lines.splice(headerIndex, 1)
      omittedLines += 1
    }
  }
  if (omittedLines) {
    const note = () => `## 截断说明\n另有 ${omittedLines} 行未纳入本次预算；可提高 Token 预算或读取完整检查点。`
    while (lines.length && estimateTokens([...lines, note()].join('\n')) > tokenBudget) {
      lines.pop()
      omittedLines += 1
      while (lines.length && !lines.at(-1)) {
        lines.pop()
        omittedLines += 1
      }
      if (lines.length && lines.at(-1).startsWith('## ') && !essentialGroups.has(lines.at(-1).slice(3))) {
        lines.pop()
        omittedLines += 1
      }
    }
    lines.push(note())
  }
  return {
    taskId: state.taskId,
    projectPath: state.projectPath,
    updatedAt: state.updatedAt,
    revision: state.revision,
    estimatedTokens: estimateTokens(lines.join('\n')),
    tokenBudget,
    staleFiles: staleFiles.map((file) => file.path),
    omittedLines,
    markdown: lines.join('\n').trim(),
  }
}

export async function taskledgerCheckpoint(args) {
  const taskId = safeId(args.taskId)
  const file = taskFile(taskId)
  const previous = await readJson(file, null)
  const project = await existingWorkspacePath(args.projectPath || '.')
  if (!(await fs.stat(project)).isDirectory()) throw new Error('projectPath 必须是目录')
  const timestamp = now()
  const files = await Promise.all((args.files || []).slice(0, 50).map(inspectFile))
  const state = {
    schema: 'taskledger.v1',
    taskId,
    projectPath: relativeWorkspace(project),
    createdAt: previous?.createdAt || timestamp,
    updatedAt: timestamp,
    revision: (previous?.revision || 0) + 1,
    objective: requiredString(args.objective, '任务目标', 6000),
    nextStep: requiredString(args.nextStep, '下一步', 4000),
    decisions: stringList(args.decisions, '决定'),
    commands: stringList(args.commands, '命令'),
    tests: stringList(args.tests, '测试'),
    openQuestions: stringList(args.openQuestions, '待确认事项', 20),
    files,
    events: [
      ...(previous?.events || []),
      { at: timestamp, kind: 'checkpoint', summary: `保存修订 ${(previous?.revision || 0) + 1}`, detail: '' },
    ].slice(-500),
  }
  await writeJsonAtomic(file, state)
  const resume = await buildResume(state, boundedInteger(args.previewBudget, 1000, 256, 6000))
  return {
    saved: true,
    taskId,
    checkpoint: relativeWorkspace(file),
    revision: state.revision,
    fileCount: files.length,
    hashedFileCount: files.filter((item) => item.sha256).length,
    resume,
  }
}

export async function taskledgerResume(args) {
  const taskId = safeId(args.taskId)
  const state = await readJson(taskFile(taskId), null)
  if (!state) throw new Error(`找不到任务检查点：${taskId}`)
  return buildResume(state, boundedInteger(args.tokenBudget, 1800, 256, 12000))
}

export async function taskledgerEvent(args) {
  const taskId = safeId(args.taskId)
  const file = taskFile(taskId)
  const state = await readJson(file, null)
  if (!state) throw new Error(`请先为任务 ${taskId} 创建检查点`)
  const allowed = ['decision', 'command', 'test', 'blocker', 'note']
  if (!allowed.includes(args.kind)) throw new Error(`事件类型必须是：${allowed.join(', ')}`)
  const event = {
    at: now(),
    kind: args.kind,
    summary: requiredString(args.summary, '事件摘要', 3000),
    detail: typeof args.detail === 'string' ? args.detail.slice(0, 10000) : '',
  }
  state.events = [...(state.events || []), event].slice(-500)
  state.updatedAt = event.at
  await writeJsonAtomic(file, state)
  return { saved: true, taskId, event, eventCount: state.events.length }
}

export async function taskledgerList() {
  await fs.mkdir(TASKS_DIR, { recursive: true })
  const files = (await fs.readdir(TASKS_DIR)).filter((file) => file.endsWith('.json'))
  const tasks = await Promise.all(files.map(async (file) => {
    const state = await readJson(path.join(TASKS_DIR, file), null)
    return state && {
      taskId: state.taskId,
      projectPath: state.projectPath,
      updatedAt: state.updatedAt,
      revision: state.revision,
      objective: state.objective.slice(0, 240),
      nextStep: state.nextStep.slice(0, 240),
      eventCount: state.events?.length || 0,
    }
  }))
  return { tasks: tasks.filter(Boolean).sort((a, b) => b.updatedAt.localeCompare(a.updatedAt)) }
}
