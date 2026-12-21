import { createHash, randomUUID } from 'node:crypto'
import { createReadStream } from 'node:fs'
import fs from 'node:fs/promises'
import path from 'node:path'
import { withFileLock } from './lock.js'
import { recordSessionReview } from './session-review.js'
import {
  DATA_DIR, WORKSPACE_ROOT, appendJsonl, boundedInteger, existingWorkspacePath, hashText, now,
  readJson, relativeWorkspace, requiredString, resolveWorkspace, safeId, writeJsonAtomic,
} from './lib.js'

const OUTPUT_DIR = path.join(DATA_DIR, 'outputs')
const REGISTRY_FILE = path.join(OUTPUT_DIR, 'registry.json')
const PLAN_DIR = path.join(OUTPUT_DIR, 'plans')
const BATCH_DIR = path.join(OUTPUT_DIR, 'batches')
const QUARANTINE_DIR = path.join(DATA_DIR, 'quarantine')
const AUDIT_FILE = path.join(OUTPUT_DIR, 'audit.jsonl')
const HARD_DIRECTORIES = new Set(['.git', '.ssh', '.gnupg', '.aws', '.config', '.kube', '.azure', '.docker'])
const HARD_FILES = new Set([
  '.env', '.gitignore', '.gitattributes', 'id_rsa', 'id_ed25519', 'credentials.json', 'secrets.json',
  'package.json', 'package-lock.json', 'pnpm-lock.yaml', 'yarn.lock', 'bun.lock', 'bun.lockb',
  'tsconfig.json', 'pyproject.toml', 'cargo.toml', 'go.mod', 'requirements.txt', 'dockerfile',
  'agents.md', 'kimi.plugin.json',
])
const SAFE_DIRECTORIES = new Set(['__pycache__', '.pytest_cache', '.mypy_cache', '.ruff_cache', '.agentos-test-fixtures'])
const REVIEW_DIRECTORIES = new Set([
  'coverage', 'test-results', 'test-output', 'playwright-report', '.playwright-cli', '.playwright-mcp',
  'tmp', 'temp', '.tmp', '.scratch', 'scratch', 'logs', '.artifacts', '.cache', '.build-temp', 'transcripts',
])
const SKIP_DIRECTORIES = new Set(['.git', 'node_modules', '.venv', 'venv', '.dotnet', 'Library'])
const SAFE_EXTENSIONS = new Set(['.tmp', '.temp', '.pyc', '.pyo', '.tsbuildinfo'])
const REVIEW_EXTENSIONS = new Set(['.log', '.bak', '.old', '.orig', '.rej', '.coverage'])

function inside(root, candidate) {
  const relative = path.relative(root, candidate)
  return relative === '' || (!relative.startsWith('..') && !path.isAbsolute(relative))
}

function ensureDataLocation() {
  if (!inside(WORKSPACE_ROOT, DATA_DIR) || DATA_DIR === WORKSPACE_ROOT) {
    throw new Error('OutputLedger 的数据目录必须位于工作区内的独立子目录')
  }
}

function emptyRegistry() {
  return { schema: 'outputledger.v1', artifacts: [] }
}

async function loadRegistry() {
  return (await readJson(REGISTRY_FILE, null)) || emptyRegistry()
}

async function saveRegistry(registry) {
  await writeJsonAtomic(REGISTRY_FILE, registry)
}

async function audit(event, detail = {}) {
  await appendJsonl(AUDIT_FILE, { at: now(), event, ...detail })
}

async function assertNoSymlinkChain(absolute) {
  const relative = path.relative(WORKSPACE_ROOT, absolute)
  if (relative.startsWith('..') || path.isAbsolute(relative)) throw new Error('路径必须位于工作区内')
  let current = WORKSPACE_ROOT
  for (const segment of relative.split(path.sep).filter(Boolean)) {
    current = path.join(current, segment)
    const stat = await fs.lstat(current)
    if (stat.isSymbolicLink()) throw new Error(`清理路径不能包含符号链接：${relativeWorkspace(current)}`)
  }
}

async function resolveExisting(input, allowRoot = false) {
  const requested = requiredString(input, '文件路径', 1000)
  const candidate = resolveWorkspace(requested)
  const real = await existingWorkspacePath(requested)
  if (!allowRoot && real === WORKSPACE_ROOT) throw new Error('不能把工作区根目录作为单个产出处理')
  if (inside(DATA_DIR, real)) throw new Error('OutputLedger 自有数据不能登记为可清理产出')
  await assertNoSymlinkChain(candidate)
  return { absolute: real, relative: relativeWorkspace(real) }
}

function protectedReason(relative, policy = null) {
  const normalized = relative.toLowerCase()
  const segments = normalized.split('/')
  const basename = segments.at(-1) || ''
  if (segments.some((segment) => HARD_DIRECTORIES.has(segment))) return '系统、版本控制或凭据目录始终保护'
  if (HARD_FILES.has(basename) || basename.startsWith('.env.') || /(?:private|secret|credential).*\.(?:json|txt|key|pem)$/u.test(basename)) {
    return '项目关键配置或潜在凭据文件始终保护'
  }
  if (policy) {
    for (const prefix of policy.extraProtectedPaths || []) {
      const p = String(prefix).toLowerCase().replace(/^\/+/, '')
      if (p && (normalized === p.replace(/\/$/, '') || normalized.startsWith(p))) {
        return `受工作区自定义策略保护（${prefix}）`
      }
    }
    const ext = path.extname(basename)
    if (ext && (policy.extraProtectedExtensions || []).includes(ext)) {
      return `受工作区自定义扩展名策略保护（${ext}）`
    }
  }
  return ''
}

async function loadWorkspacePolicy() {
  const saved = await readJson(path.join(DATA_DIR, 'policy.json'), null)
  return saved && typeof saved === 'object' ? saved : null
}

function ruleClassification(relative, kind, policy = null) {
  const hard = protectedReason(relative, policy)
  if (hard) return { disposition: 'protected', reason: hard, source: 'protected-rule' }
  const segments = relative.toLowerCase().split('/')
  const basename = segments.at(-1) || ''
  if (kind === 'directory') {
    if (SAFE_DIRECTORIES.has(basename) || /^\.agentos-test-/u.test(basename)) {
      return { disposition: 'disposable', reason: '明确的测试夹具或可再生缓存目录', source: 'rule' }
    }
    if (REVIEW_DIRECTORIES.has(basename)) {
      return { disposition: 'review', reason: '名称像临时产物，但也可能包含有效结果，需人工确认', source: 'rule' }
    }
  }
  const extension = path.extname(basename)
  if (SAFE_EXTENSIONS.has(extension)) return { disposition: 'disposable', reason: '明确的临时文件或可再生构建副作用', source: 'rule' }
  if (REVIEW_EXTENSIONS.has(extension)) return { disposition: 'review', reason: '备份、日志或覆盖率文件可能需要保留', source: 'rule' }
  return { disposition: 'review', reason: '没有足够来源信息，默认不自动清理', source: 'default' }
}

function classificationFor(relative, kind, record, policy = null) {
  const hard = protectedReason(relative, policy)
  if (hard) return { disposition: 'protected', reason: hard, source: 'protected-rule' }
  if (record) {
    if (record.status === 'quarantined' || record.status === 'purged') {
      return { disposition: 'protected', reason: `当前状态为 ${record.status}`, source: 'registry' }
    }
    if (record.userReview?.fingerprint === record.current?.fingerprint) {
      if (record.userReview.state === 'kept') return { disposition: 'protected', reason: '用户选择保留', source: 'user' }
      if (record.userReview.state === 'deferred') return { disposition: 'review', reason: '用户选择稍后处理', source: 'user' }
    }
    return { disposition: record.disposition, reason: record.reason, source: 'registry' }
  }
  return ruleClassification(relative, kind, policy)
}

async function hashFileStream(file) {
  const hash = createHash('sha256')
  for await (const chunk of createReadStream(file)) hash.update(chunk)
  return hash.digest('hex')
}

async function snapshot(absolute, withHash = true, limits = {}) {
  const maxFiles = limits.maxFiles || 10000
  let totalBytes = 0
  let fileCount = 0
  let newestMtimeMs = 0
  const entries = []
  async function walk(current, relativeBase) {
    const stat = await fs.lstat(current)
    if (stat.isSymbolicLink()) throw new Error(`产出内部不能包含符号链接：${relativeWorkspace(current)}`)
    if (stat.isDirectory()) {
      const children = await fs.readdir(current)
      children.sort()
      for (const child of children) await walk(path.join(current, child), relativeBase ? `${relativeBase}/${child}` : child)
      return
    }
    if (!stat.isFile()) throw new Error(`不支持的文件类型：${relativeWorkspace(current)}`)
    fileCount += 1
    if (fileCount > maxFiles) throw new Error(`单个产出的文件数超过 ${maxFiles}，为安全起见不纳入清理计划`)
    totalBytes += stat.size
    newestMtimeMs = Math.max(newestMtimeMs, stat.mtimeMs)
    entries.push({ path: relativeBase, size: stat.size, mtimeMs: stat.mtimeMs, file: current })
  }
  const rootStat = await fs.lstat(absolute)
  if (rootStat.isSymbolicLink()) throw new Error('不能处理符号链接')
  if (rootStat.isDirectory()) await walk(absolute, '')
  else if (rootStat.isFile()) await walk(absolute, path.basename(absolute))
  else throw new Error('只支持普通文件或目录')
  let fingerprint = null
  if (withHash) {
    const hash = createHash('sha256')
    for (const entry of entries) {
      hash.update(JSON.stringify({ path: entry.path, size: entry.size, mtimeMs: entry.mtimeMs }))
      hash.update(await hashFileStream(entry.file))
    }
    fingerprint = hash.digest('hex')
  }
  return {
    kind: rootStat.isDirectory() ? 'directory' : 'file',
    sizeBytes: totalBytes,
    fileCount,
    lastModified: new Date(newestMtimeMs || rootStat.mtimeMs).toISOString(),
    newestMtimeMs: newestMtimeMs || rootStat.mtimeMs,
    fingerprint,
  }
}

function publicRecord(record) {
  const { history, current, ...rest } = record
  return { ...rest, current: current ? { ...current, fingerprint: current.fingerprint } : null, historyCount: history?.length || 0 }
}

export async function outputTrack(args) {
  return withFileLock(REGISTRY_FILE, () => trackUnlocked(args))
}

async function trackUnlocked(args) {
  ensureDataLocation()
  const target = await resolveExisting(args.path)
  const kind = args.kind || 'unknown'
  if (!['deliverable', 'source', 'intermediate', 'test', 'cache', 'log', 'scratch', 'unknown'].includes(kind)) throw new Error('未知产出类型')
  let disposition = args.disposition || (['deliverable', 'source'].includes(kind) ? 'protected' : 'review')
  if (!['protected', 'review', 'disposable'].includes(disposition)) throw new Error('未知保留策略')
  if (['deliverable', 'source'].includes(kind) && disposition !== 'protected') throw new Error('交付物和源文件必须设为 protected')
  const policy = await loadWorkspacePolicy()
  const hard = protectedReason(target.relative, policy)
  if (hard && disposition !== 'protected') throw new Error(hard)
  if (hard) disposition = 'protected'
  const reason = requiredString(args.reason, '产生原因或保留依据', 2000)
  const registry = await loadRegistry()
  const existing = registry.artifacts.find((item) => item.path === target.relative)
  const timestamp = now()
  const current = await snapshot(target.absolute, true)
  const record = {
    id: existing?.id || `OUT-${randomUUID().replaceAll('-', '').slice(0, 16)}`,
    path: target.relative,
    taskId: safeId(args.taskId || 'main'),
    kind,
    disposition,
    reason,
    createdBy: requiredString(args.createdBy || 'agent', '创建者', 200),
    parents: Array.isArray(args.parents) ? args.parents.slice(0, 20).map((item) => safeId(item, 'parent')) : [],
    tags: Array.isArray(args.tags) ? args.tags.slice(0, 12).map((item) => requiredString(item, '标签', 80)) : [],
    ttlHours: boundedInteger(args.ttlHours, 24, 0, 8760),
    status: 'active',
    createdAt: existing?.createdAt || timestamp,
    updatedAt: timestamp,
    current,
    userReview: existing?.current?.fingerprint === current.fingerprint ? existing.userReview : null,
    history: [...(existing?.history || []), ...(existing?.current ? [{ at: existing.updatedAt, ...existing.current }] : [])].slice(-10),
  }
  if (existing) Object.assign(existing, record)
  else registry.artifacts.push(record)
  registry.artifacts.sort((a, b) => a.path.localeCompare(b.path))
  await saveRegistry(registry)
  await audit('track', { outputId: record.id, path: record.path, disposition })
  return { saved: true, output: publicRecord(record) }
}

export async function outputFinalize(args) {
  ensureDataLocation()
  if (!Array.isArray(args.items) || args.items.length > 100) throw new Error('交付前分类必须提供 0–100 个明确产出')
  if (!args.items.length && !String(args.noOutputsReason || '').trim()) throw new Error('没有新增产出时请提供 noOutputsReason')
  const taskId = safeId(args.taskId || 'main')
  const recorded = []
  const rejected = []
  for (const item of args.items) {
    try {
      if (!item || typeof item !== 'object' || Array.isArray(item)) throw new Error('产出分类项必须是对象')
      const result = await outputTrack({
        ...item,
        taskId,
        createdBy: args.createdBy || item.createdBy || 'agent',
      })
      recorded.push(result.output)
    } catch (error) {
      rejected.push({ path: item?.path || '(未提供路径)', reason: error.message })
    }
  }
  const summarize = (item) => ({
    outputId: item.id,
    path: item.path,
    kind: item.kind,
    disposition: item.disposition,
    reason: item.reason,
    sizeBytes: item.current?.sizeBytes || 0,
    fingerprint: item.current?.fingerprint,
    ttlHours: item.ttlHours,
  })
  const deliverables = recorded.filter((item) => item.kind === 'deliverable')
  const protectedItems = recorded.filter((item) => item.disposition === 'protected')
  const cleanupCandidates = recorded.filter((item) => item.disposition === 'disposable')
  const review = recorded.filter((item) => item.disposition === 'review')
  let cleanupPlan = null
  if (args.prepareCleanup !== false && cleanupCandidates.length) {
    cleanupPlan = await outputClean({ paths: cleanupCandidates.map((item) => item.path) })
  }
  const readyForDelivery = deliverables.length > 0 && review.length === 0 && rejected.length === 0
  await audit('finalize', {
    taskId,
    recorded: recorded.length,
    deliverables: deliverables.length,
    cleanupCandidates: cleanupCandidates.length,
    rejected: rejected.length,
    readyForDelivery,
    cleanupPlanId: cleanupPlan?.planId,
  })
  await recordSessionReview(args, { recorded, rejected })
  return {
    saved: recorded.length > 0 || args.items.length === 0,
    taskId,
    readyForDelivery,
    counts: {
      recorded: recorded.length,
      deliverables: deliverables.length,
      protected: protectedItems.length,
      disposable: cleanupCandidates.length,
      review: review.length,
      rejected: rejected.length,
    },
    deliverables: deliverables.map(summarize),
    protectedItems: protectedItems.map(summarize),
    cleanupCandidates: cleanupCandidates.map(summarize),
    review: review.map(summarize),
    rejected,
    cleanupPlan,
    note: cleanupPlan
      ? '分类和隔离计划已保存，原文件尚未移动。向用户展示 cleanupPlan 并取得明确确认后，才能交给 output_clean 执行。'
      : '分类已保存；没有生成隔离计划，原文件未改变。',
  }
}

function candidateName(relative, kind, record) {
  if (record) return true
  const basename = (relative.split('/').at(-1) || '').toLowerCase()
  if (kind === 'directory') return SAFE_DIRECTORIES.has(basename) || REVIEW_DIRECTORIES.has(basename) || /^\.agentos-test-/u.test(basename)
  const extension = path.extname(basename)
  return SAFE_EXTENSIONS.has(extension) || REVIEW_EXTENSIONS.has(extension)
}

export async function outputScan(args) {
  ensureDataLocation()
  const root = await resolveExisting(args.projectPath || '.', true)
  const rootStat = await fs.stat(root.absolute)
  if (!rootStat.isDirectory()) throw new Error('扫描根路径必须是目录')
  const minAgeMinutes = boundedInteger(args.minAgeMinutes, 60, 0, 525600)
  const maxDepth = boundedInteger(args.maxDepth, 6, 0, 20)
  const maxFiles = boundedInteger(args.maxFiles, 5000, 1, 50000)
  const maxItems = boundedInteger(args.maxItems, 100, 1, 500)
  const registry = await loadRegistry()
  const policy = await loadWorkspacePolicy()
  const records = new Map(registry.artifacts.map((item) => [item.path, item]))
  const items = []
  const skipped = { symlinks: 0, protected: 0, fresh: 0, ignored: 0 }
  let visited = 0
  let truncated = false
  const cutoff = Date.now() - minAgeMinutes * 60000
  async function addCandidate(absolute, relative, record) {
    const stat = await fs.lstat(absolute)
    const kind = stat.isDirectory() ? 'directory' : 'file'
    const snap = await snapshot(absolute, false, { maxFiles })
    if (snap.newestMtimeMs > cutoff && record?.disposition !== 'protected') {
      skipped.fresh += 1
      return
    }
    const classification = classificationFor(relative, kind, record, policy)
    if (classification.disposition === 'protected' && !args.includeProtected) {
      skipped.protected += 1
      return
    }
    if (items.length >= maxItems) {
      truncated = true
      return
    }
    items.push({
      path: relative,
      outputId: record?.id,
      taskId: record?.taskId,
      kind,
      disposition: classification.disposition,
      reason: classification.reason,
      source: classification.source,
      sizeBytes: snap.sizeBytes,
      fileCount: snap.fileCount,
      lastModified: snap.lastModified,
    })
  }
  // Breadth-first traversal ensures top-level & shallow workspace candidates are always discovered first
  const queue = [{ absolute: root.absolute, depth: 0 }]
  while (queue.length) {
    if (visited >= maxFiles || items.length >= maxItems) {
      truncated = true
      break
    }
    const { absolute, depth } = queue.shift()
    if (depth > maxDepth) {
      truncated = true
      continue
    }
    let entries
    try {
      entries = await fs.readdir(absolute, { withFileTypes: true })
    } catch {
      continue
    }
    entries.sort((a, b) => a.name.localeCompare(b.name))
    for (const entry of entries) {
      if (visited >= maxFiles || items.length >= maxItems) {
        truncated = true
        break
      }
      const child = path.join(absolute, entry.name)
      if (inside(DATA_DIR, child)) continue
      const relative = relativeWorkspace(child)
      if (entry.isSymbolicLink()) {
        skipped.symlinks += 1
        continue
      }
      const kind = entry.isDirectory() ? 'directory' : entry.isFile() ? 'file' : 'other'
      if (kind === 'other') continue
      if (kind === 'directory' && SKIP_DIRECTORIES.has(entry.name.toLowerCase()) && !records.has(relative)) {
        skipped.ignored += 1
        continue
      }
      visited += 1
      const record = records.get(relative)
      if (candidateName(relative, kind, record)) {
        try {
          await addCandidate(child, relative, record)
        } catch {
          skipped.ignored += 1
        }
        if (kind === 'directory') continue
      }
      if (kind === 'directory' && depth + 1 <= maxDepth) {
        queue.push({ absolute: child, depth: depth + 1 })
      }
    }
  }
  const totals = { protected: 0, review: 0, disposable: 0 }
  for (const item of items) totals[item.disposition] += item.sizeBytes
  return {
    scannedRoot: root.relative,
    visitedEntries: visited,
    itemCount: items.length,
    totalBytes: items.reduce((sum, item) => sum + item.sizeBytes, 0),
    totalsByDisposition: totals,
    minAgeMinutes,
    truncated,
    skipped,
    items,
    note: '扫描完全只读；disposable 也只是候选，必须另行生成清理计划。',
  }
}

function planDigest(plan) {
  return hashText(JSON.stringify({
    planId: plan.planId,
    operation: plan.operation,
    items: plan.items.map((item) => ({
      path: item.path,
      quarantinePath: item.quarantinePath || null,
      fingerprint: item.fingerprint,
      batchId: item.batchId,
    })),
  }))
}

async function makePlan(operation, items) {
  const timestamp = now()
  const plan = {
    schema: 'outputledger.plan.v1',
    planId: `${operation}-${randomUUID().replaceAll('-', '').slice(0, 16)}`,
    operation,
    createdAt: timestamp,
    status: 'planned',
    items,
    totalBytes: items.reduce((sum, item) => sum + item.sizeBytes, 0),
  }
  plan.approvalDigest = planDigest(plan)
  await writeJsonAtomic(path.join(PLAN_DIR, `${plan.planId}.json`), plan)
  return plan
}

export async function outputClean(args) {
  return withFileLock(REGISTRY_FILE, () => cleanUnlocked(args))
}

async function cleanUnlocked(args) {
  ensureDataLocation()
  const dryRun = args.dryRun !== false
  if (dryRun) {
    if (!Array.isArray(args.paths) || args.paths.length === 0 || args.paths.length > 100) throw new Error('预览清理必须提供 1–100 个明确路径')
    const registry = await loadRegistry()
    const policy = await loadWorkspacePolicy()
    const items = []
    const rejected = []
    for (const input of args.paths) {
      try {
        const target = await resolveExisting(input)
        const record = registry.artifacts.find((item) => item.path === target.relative)
        const snap = await snapshot(target.absolute, true)
        const classification = classificationFor(target.relative, snap.kind, record, policy)
        if (classification.disposition !== 'disposable') throw new Error(classification.reason)
        assertRegisteredChildren(target.relative, registry, policy)
        items.push({
          path: target.relative,
          outputId: record?.id,
          kind: snap.kind,
          sizeBytes: snap.sizeBytes,
          fileCount: snap.fileCount,
          fingerprint: snap.fingerprint,
          reason: classification.reason,
          source: classification.source,
        })
      } catch (error) {
        rejected.push({ path: input, reason: error.message })
      }
    }
    if (!items.length) return { dryRun: true, planned: false, rejected, message: '没有符合清理条件的项目，未创建计划。' }
    const plan = await makePlan('quarantine', items)
    await audit('clean_plan', { planId: plan.planId, count: items.length, totalBytes: plan.totalBytes })
    return {
      dryRun: true,
      planned: true,
      planId: plan.planId,
      approvalDigest: plan.approvalDigest,
      itemCount: items.length,
      totalBytes: plan.totalBytes,
      items,
      rejected,
      permanent: false,
      note: '确认后只会移入隔离区，空间要等永久清除后才释放。执行前请向用户展示计划并取得明确确认。',
    }
  }
  const planId = safeId(args.planId || '', 'plan')
  const plan = await readJson(path.join(PLAN_DIR, `${planId}.json`), null)
  if (!plan || plan.operation !== 'quarantine') throw new Error('找不到隔离清理计划')
  if (plan.status !== 'planned') throw new Error(`计划状态为 ${plan.status}，不能重复执行`)
  if (!args.approvalDigest || args.approvalDigest !== plan.approvalDigest || plan.approvalDigest !== planDigest(plan)) throw new Error('确认摘要无效；请重新生成并审阅清理计划')
  const registry = await loadRegistry()
  const policy = await loadWorkspacePolicy()
  for (const item of plan.items) {
    const target = await resolveExisting(item.path)
    const record = registry.artifacts.find((entry) => entry.path === item.path)
    const snap = await snapshot(target.absolute, true)
    const classification = classificationFor(item.path, snap.kind, record, policy)
    if (classification.disposition !== 'disposable') throw new Error(`执行前策略已变化，整批取消：${item.path}`)
    assertRegisteredChildren(item.path, registry, policy)
    if (snap.fingerprint !== item.fingerprint) throw new Error(`执行前文件已变化，整批取消：${item.path}`)
  }
  const batchId = `batch-${randomUUID().replaceAll('-', '').slice(0, 16)}`
  const batchDir = path.join(QUARANTINE_DIR, batchId)
  await fs.mkdir(batchDir, { recursive: true })
  const batch = { schema: 'outputledger.batch.v1', batchId, planId, createdAt: now(), status: 'quarantined', items: [] }
  const moved = []
  try {
    for (let index = 0; index < plan.items.length; index += 1) {
      const item = plan.items[index]
      const source = resolveWorkspace(item.path)
      const quarantine = path.join(batchDir, `${index}-${path.basename(item.path)}`)
      await fs.rename(source, quarantine)
      const entry = { ...item, quarantinePath: relativeWorkspace(quarantine), quarantinedAt: now(), status: 'quarantined' }
      batch.items.push(entry)
      moved.push(entry)
      await writeJsonAtomic(path.join(BATCH_DIR, `${batchId}.json`), batch)
    }
  } catch (error) {
    for (const entry of [...moved].reverse()) {
      try {
        const destination = resolveWorkspace(entry.path)
        await fs.mkdir(path.dirname(destination), { recursive: true })
        await assertNoSymlinkChain(path.dirname(destination))
        if (await fs.lstat(destination).catch(() => null)) throw new Error('原位置已有新内容')
        await fs.rename(resolveWorkspace(entry.quarantinePath), destination)
        entry.status = 'restored'
        entry.restoredAt = now()
      } catch {
        entry.status = 'rollback_failed'
      }
    }
    batch.status = 'apply_failed'
    await writeJsonAtomic(path.join(BATCH_DIR, `${batchId}.json`), batch)
    throw new Error(`隔离失败，已尝试回滚：${error.message}`)
  }
  for (const entry of batch.items) {
    const record = registry.artifacts.find((item) => item.path === entry.path)
    if (record) {
      record.status = 'quarantined'
      record.batchId = batchId
      record.updatedAt = now()
    }
  }
  await saveRegistry(registry)
  plan.status = 'applied'
  plan.batchId = batchId
  await writeJsonAtomic(path.join(PLAN_DIR, `${planId}.json`), plan)
  await audit('quarantine', { planId, batchId, count: batch.items.length, totalBytes: plan.totalBytes })
  return {
    dryRun: false,
    batchId,
    quarantined: batch.items.length,
    quarantinedBytes: plan.totalBytes,
    freedBytes: 0,
    items: batch.items.map((item) => ({ path: item.path, quarantinePath: item.quarantinePath, status: item.status })),
    note: '已隔离，可恢复；磁盘空间尚未释放。',
  }
}

export async function outputRestore(args) {
  return withFileLock(REGISTRY_FILE, () => restoreUnlocked(args))
}

async function restoreUnlocked(args) {
  ensureDataLocation()
  const batchId = safeId(args.batchId || '', 'batch')
  const batch = await readJson(path.join(BATCH_DIR, `${batchId}.json`), null)
  if (!batch) throw new Error('找不到隔离批次')
  const explicitPaths = Array.isArray(args.paths) && args.paths.length ? [...new Set(args.paths)] : null
  const selected = explicitPaths
    ? batch.items.filter((item) => explicitPaths.includes(item.path))
    : batch.items.filter((item) => item.status === 'quarantined')
  if (explicitPaths) {
    const matched = new Set(selected.map((item) => item.path))
    const missing = explicitPaths.filter((item) => !matched.has(item))
    if (missing.length) throw new Error(`批次中找不到指定路径：${missing.join('、')}`)
  }
  if (!selected.length) throw new Error('该批次没有匹配的待恢复项目')
  for (const item of selected) {
    if (item.status !== 'quarantined') throw new Error(`${item.path} 当前为 ${item.status}，不能恢复`)
    const destination = resolveWorkspace(item.path)
    if (await fs.lstat(destination).catch(() => null)) throw new Error(`原位置已有新文件，拒绝覆盖：${item.path}`)
    await assertNoSymlinkChain(resolveWorkspace(item.quarantinePath))
  }
  const restored = []
  for (const item of selected) {
    const destination = resolveWorkspace(item.path)
    await fs.mkdir(path.dirname(destination), { recursive: true })
    await assertNoSymlinkChain(path.dirname(destination))
    if (await fs.lstat(destination).catch(() => null)) throw new Error(`原位置已有新文件，拒绝覆盖：${item.path}`)
    await fs.rename(resolveWorkspace(item.quarantinePath), destination)
    item.status = 'restored'
    item.restoredAt = now()
    restored.push(item.path)
  }
  batch.status = batch.items.every((item) => item.status === 'restored' || item.status === 'purged') ? 'closed' : 'partially_restored'
  await writeJsonAtomic(path.join(BATCH_DIR, `${batchId}.json`), batch)
  const registry = await loadRegistry()
  for (const record of registry.artifacts) {
    if (restored.includes(record.path)) {
      record.status = 'active'
      delete record.batchId
      record.updatedAt = now()
    }
  }
  await saveRegistry(registry)
  await audit('restore', { batchId, count: restored.length, paths: restored })
  return { batchId, restored: restored.length, paths: restored }
}

export async function outputPurge(args) {
  return withFileLock(REGISTRY_FILE, () => purgeUnlocked(args))
}

async function purgeUnlocked(args) {
  ensureDataLocation()
  const dryRun = args.dryRun !== false
  if (dryRun) {
    const olderThanDays = boundedInteger(args.olderThanDays, 7, 0, 3650)
    const cutoff = Date.now() - olderThanDays * 86400000
    const names = await fs.readdir(BATCH_DIR).catch(() => [])
    const items = []
    for (const name of names.filter((item) => item.endsWith('.json'))) {
      const batch = await readJson(path.join(BATCH_DIR, name), null)
      if (!batch || (Array.isArray(args.batchIds) && args.batchIds.length && !args.batchIds.includes(batch.batchId))) continue
      for (const item of batch.items || []) {
        if (item.status !== 'quarantined' || Date.parse(item.quarantinedAt) > cutoff) continue
        const absolute = resolveWorkspace(item.quarantinePath)
        if (!inside(QUARANTINE_DIR, absolute)) throw new Error('隔离清单包含越界路径')
        await assertNoSymlinkChain(absolute)
        const snap = await snapshot(absolute, true)
        items.push({ ...item, batchId: batch.batchId, fingerprint: snap.fingerprint, sizeBytes: snap.sizeBytes, fileCount: snap.fileCount, kind: snap.kind })
      }
    }
    if (!items.length) return { dryRun: true, planned: false, itemCount: 0, totalBytes: 0, message: '没有符合保留期限的隔离项目。' }
    const plan = await makePlan('purge', items)
    await audit('purge_plan', { planId: plan.planId, count: items.length, totalBytes: plan.totalBytes })
    return {
      dryRun: true,
      planned: true,
      planId: plan.planId,
      approvalDigest: plan.approvalDigest,
      itemCount: items.length,
      totalBytes: plan.totalBytes,
      olderThanDays,
      items: items.map((item) => ({ path: item.path, batchId: item.batchId, quarantinePath: item.quarantinePath, sizeBytes: item.sizeBytes })),
      permanent: true,
      note: '永久清除不可撤销。执行前必须向用户展示清单并取得明确确认。',
    }
  }
  const planId = safeId(args.planId || '', 'purge plan')
  const plan = await readJson(path.join(PLAN_DIR, `${planId}.json`), null)
  if (!plan || plan.operation !== 'purge') throw new Error('找不到永久清除计划')
  if (plan.status !== 'planned') throw new Error(`计划状态为 ${plan.status}，不能重复执行`)
  if (!args.approvalDigest || args.approvalDigest !== plan.approvalDigest || plan.approvalDigest !== planDigest(plan)) throw new Error('确认摘要无效；请重新生成并审阅永久清除计划')
  const batches = new Map()
  for (const item of plan.items) {
    const batchFile = path.join(BATCH_DIR, `${item.batchId}.json`)
    const batch = batches.get(item.batchId) || await readJson(batchFile, null)
    if (!batch) throw new Error(`找不到隔离批次：${item.batchId}`)
    batches.set(item.batchId, batch)
    const target = batch.items.find((entry) => entry.path === item.path && entry.quarantinePath === item.quarantinePath)
    if (!target || target.status !== 'quarantined') throw new Error(`隔离项目状态已变化，整批取消：${item.path}`)
    const absolute = resolveWorkspace(item.quarantinePath)
    if (!inside(QUARANTINE_DIR, absolute)) throw new Error('隔离清单包含越界路径')
    await assertNoSymlinkChain(absolute)
    const snap = await snapshot(absolute, true)
    if (snap.fingerprint !== item.fingerprint) throw new Error(`隔离项目已变化，整批取消：${item.path}`)
  }
  const purged = []
  function refreshStatus(batch) {
    const statuses = batch.items.map((item) => item.status)
    if (statuses.every((status) => status === 'restored' || status === 'purged')) batch.status = 'closed'
    else if (statuses.includes('purged')) batch.status = 'partially_purged'
    else if (statuses.includes('restored')) batch.status = 'partially_restored'
    else batch.status = 'quarantined'
  }
  async function persistProgress(status) {
    const touched = new Set(purged.map((item) => item.batchId))
    for (const batchId of touched) {
      const batch = batches.get(batchId)
      refreshStatus(batch)
      await writeJsonAtomic(path.join(BATCH_DIR, `${batchId}.json`), batch)
    }
    const registry = await loadRegistry()
    for (const record of registry.artifacts) {
      if (purged.some((item) => item.path === record.path && item.batchId === record.batchId)) {
        record.status = 'purged'
        record.updatedAt = now()
      }
    }
    await saveRegistry(registry)
    plan.status = status
    await writeJsonAtomic(path.join(PLAN_DIR, `${planId}.json`), plan)
  }
  try {
    for (const item of plan.items) {
      const batch = batches.get(item.batchId)
      const target = batch.items.find((entry) => entry.path === item.path && entry.quarantinePath === item.quarantinePath)
      if (!target || target.status !== 'quarantined') throw new Error(`隔离项目状态已变化：${item.path}`)
      const absolute = resolveWorkspace(item.quarantinePath)
      if (!inside(QUARANTINE_DIR, absolute)) throw new Error('隔离清单包含越界路径')
      await assertNoSymlinkChain(absolute)
      const snap = await snapshot(absolute, true)
      if (snap.fingerprint !== item.fingerprint) throw new Error(`隔离项目已变化：${item.path}`)
      await fs.rm(absolute, { recursive: true, force: false })
      target.status = 'purged'
      target.purgedAt = now()
      purged.push(item)
      refreshStatus(batch)
      await writeJsonAtomic(path.join(BATCH_DIR, `${item.batchId}.json`), batch)
    }
  } catch (error) {
    let persistenceError = ''
    try {
      await persistProgress(purged.length === plan.items.length ? 'applied' : 'partially_applied')
    } catch (saveError) {
      persistenceError = `；清除状态保存也需检查：${saveError.message}`
    }
    throw new Error(`永久清除中途停止，已清除 ${purged.length} 项，其余未继续：${error.message}${persistenceError}`)
  }
  await persistProgress('applied')
  const touched = new Set(purged.map((item) => item.batchId))
  const freedBytes = purged.reduce((sum, item) => sum + item.sizeBytes, 0)
  await audit('purge', { planId, batchIds: [...touched], count: purged.length, freedBytes })
  return { dryRun: false, purged: purged.length, freedBytes, paths: purged.map((item) => item.path), permanent: true }
}

function assertRegisteredChildren(relative, registry, policy) {
  for (const parent of registry.artifacts) {
    if (parent.status !== 'active' || !relative.toLowerCase().startsWith(parent.path.toLowerCase() + '/')) continue
    if (parent.disposition === 'protected' || ['kept', 'deferred'].includes(parent.userReview?.state)) {
      throw new Error('上级目录被保留或延期：' + parent.path)
    }
  }
  const prefix = relative.toLowerCase() + '/'
  for (const child of registry.artifacts) {
    if (child.status !== 'active' || !child.path.toLowerCase().startsWith(prefix)) continue
    const classification = classificationFor(child.path, child.current?.kind, child, policy)
    if (classification.disposition !== 'disposable') throw new Error('目录包含尚未同意清理或受保护的登记项：' + child.path)
  }
}

export async function outputReview(args = {}) {
  ensureDataLocation()
  if (args.action === 'decide') {
    return withFileLock(REGISTRY_FILE, async () => {
      if (!['pending', 'deferred', 'kept'].includes(args.decision)) throw new Error('未知审核决定')
      const registry = await loadRegistry()
      const target = await resolveExisting(args.path)
      const record = registry.artifacts.find((item) => item.path === target.relative && item.status === 'active')
      if (!record || record.disposition === 'protected') throw new Error('受保护产出不属于清理队列')
      const current = await snapshot(target.absolute, true)
      if (!args.fingerprint || args.fingerprint !== current.fingerprint || current.fingerprint !== record.current?.fingerprint) {
        throw new Error('文件内容已变化，请先让 AI 重新登记后审核')
      }
      const previousState = record.userReview?.state || 'pending'
      const children = registry.artifacts.filter((item) => item.status === 'active' && item.disposition !== 'protected' &&
        item.path.startsWith(record.path + '/') && (item.userReview?.state || 'pending') === previousState)
      for (const child of children) {
        const snapshotNow = await snapshot(resolveWorkspace(child.path), true)
        if (snapshotNow.fingerprint !== child.current?.fingerprint) throw new Error('子项已变化，请重新登记：' + child.path)
      }
      record.userReview = { state: args.decision, fingerprint: current.fingerprint, decidedAt: now() }
      for (const child of children) child.userReview = { ...record.userReview, fingerprint: child.current.fingerprint }
      await saveRegistry(registry)
      await audit('review', { path: record.path, decision: args.decision })
      return { saved: true }
    })
  }
  const registry = await loadRegistry()
  const items = []
  let missingCount = 0
  for (const record of registry.artifacts) {
    if (record.status !== 'active' || record.disposition === 'protected') continue
    const exists = await fs.lstat(resolveWorkspace(record.path)).catch(() => null)
    if (!exists) { missingCount++; continue }
    const reviewState = record.userReview?.fingerprint === record.current?.fingerprint ? record.userReview.state : 'pending'
    items.push({ ...publicRecord(record), reviewState, decisionAt: record.userReview?.decidedAt })
  }
  const visible = items.filter((item) => !items.some((parent) => parent !== item && parent.disposition === item.disposition &&
    parent.reviewState === item.reviewState && item.path.startsWith(parent.path + '/')))
  return { items: visible, pendingCount: visible.filter((i) => i.reviewState === 'pending').length,
    deferredCount: visible.filter((i) => i.reviewState === 'deferred').length,
    keptCount: visible.filter((i) => i.reviewState === 'kept').length, missingCount }
}

export async function outputList(args) {
  ensureDataLocation()
  const registry = await loadRegistry()
  let artifacts = registry.artifacts
  if (args.taskId) artifacts = artifacts.filter((item) => item.taskId === safeId(args.taskId))
  if (args.disposition) artifacts = artifacts.filter((item) => item.disposition === args.disposition)
  if (args.status) artifacts = artifacts.filter((item) => item.status === args.status)
  const names = await fs.readdir(BATCH_DIR).catch(() => [])
  const batches = []
  for (const name of names.filter((item) => item.endsWith('.json')).sort().slice(-20)) {
    const batch = await readJson(path.join(BATCH_DIR, name), null)
    if (batch) batches.push({
      batchId: batch.batchId,
      status: batch.status,
      createdAt: batch.createdAt,
      itemCount: batch.items?.length || 0,
      totalBytes: (batch.items || []).reduce((sum, item) => sum + (item.sizeBytes || 0), 0),
    })
  }
  return {
    artifactCount: artifacts.length,
    activeBytes: artifacts.filter((item) => item.status === 'active').reduce((sum, item) => sum + (item.current?.sizeBytes || 0), 0),
    artifacts: artifacts.map(publicRecord),
    batches: batches.reverse(),
    note: '记录包含来源与当前状态；历史版本只保留最近 10 个快照元数据，不复制文件正文。',
  }
}
