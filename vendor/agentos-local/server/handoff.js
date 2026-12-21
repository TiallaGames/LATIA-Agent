import fs from 'node:fs/promises'
import path from 'node:path'
import {
  DATA_DIR, WORKSPACE_ROOT, hashText, now, readJson, relativeWorkspace,
  resolveWorkspace, safeId, writeJsonAtomic,
} from './lib.js'
import { getLicenseStatus } from './license.js'

const OUTPUT_DIR = path.join(DATA_DIR, 'outputs')
const REGISTRY_FILE = path.join(OUTPUT_DIR, 'registry.json')
const BATCH_DIR = path.join(OUTPUT_DIR, 'batches')
const AUDIT_FILE = path.join(OUTPUT_DIR, 'audit.jsonl')
const POLICY_FILE = path.join(DATA_DIR, 'policy.json')
const HANDOFF_DIR = path.join(DATA_DIR, 'handoffs')

export const DEFAULT_POLICY = {
  schema: 'agentos.policy.v1',
  defaultTtlHours: 24,
  purgeGraceDays: 7,
  extraProtectedPaths: [],
  extraProtectedExtensions: [],
  teamNote: '',
}

export async function loadPolicy(dataDir = DATA_DIR) {
  const file = path.join(dataDir, 'policy.json')
  const saved = await readJson(file, null)
  if (!saved || typeof saved !== 'object') return { ...DEFAULT_POLICY }
  return {
    ...DEFAULT_POLICY,
    ...saved,
    extraProtectedPaths: Array.isArray(saved.extraProtectedPaths) ? saved.extraProtectedPaths.map(String) : [],
    extraProtectedExtensions: Array.isArray(saved.extraProtectedExtensions) ? saved.extraProtectedExtensions.map(String) : [],
  }
}

export async function savePolicy(policy, dataDir = DATA_DIR) {
  const lic = await getLicenseStatus()
  if (!lic.valid || !lic.features.customPolicies) {
    throw new Error('Custom workspace retention & protection policies require AgentOS Local Pro. Visit https://tialla.org/agentos/#pricing')
  }
  const clean = {
    schema: 'agentos.policy.v1',
    defaultTtlHours: Math.max(0, Math.min(8760, Number(policy.defaultTtlHours ?? 24) || 24)),
    purgeGraceDays: Math.max(0, Math.min(3650, Number(policy.purgeGraceDays ?? 7) || 7)),
    extraProtectedPaths: Array.isArray(policy.extraProtectedPaths)
      ? policy.extraProtectedPaths.map((s) => String(s).trim()).filter(Boolean).slice(0, 100)
      : [],
    extraProtectedExtensions: Array.isArray(policy.extraProtectedExtensions)
      ? policy.extraProtectedExtensions.map((s) => String(s).trim().toLowerCase()).filter((s) => s.startsWith('.')).slice(0, 50)
      : [],
    teamNote: String(policy.teamNote || '').slice(0, 1000),
    updatedAt: now(),
  }
  await writeJsonAtomic(path.join(dataDir, 'policy.json'), clean)
  return clean
}

export async function readAuditEvents(limit = 50, dataDir = DATA_DIR) {
  const file = path.join(dataDir, 'outputs', 'audit.jsonl')
  try {
    const raw = await fs.readFile(file, 'utf8')
    const lines = raw.split(/\r?\n/).filter(Boolean)
    return lines.slice(-limit).map((line) => {
      try { return JSON.parse(line) } catch { return { raw: line } }
    }).reverse()
  } catch (error) {
    if (error.code === 'ENOENT') return []
    throw error
  }
}

export async function readBatchDetails(dataDir = DATA_DIR) {
  const dir = path.join(dataDir, 'outputs', 'batches')
  const names = (await fs.readdir(dir).catch(() => [])).filter((n) => n.endsWith('.json')).sort().reverse().slice(0, 30)
  const batches = []
  for (const name of names) {
    const batch = await readJson(path.join(dir, name), null)
    if (batch) batches.push(batch)
  }
  return batches
}

function escapeHtml(s) {
  return String(s ?? '')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;')
}

function fmtBytes(bytes) {
  const n = Number(bytes || 0)
  if (n < 1024) return `${n} B`
  if (n < 1048576) return `${(n / 1024).toFixed(1)} KB`
  if (n < 1073741824) return `${(n / 1048576).toFixed(2)} MB`
  return `${(n / 1073741824).toFixed(2)} GB`
}

function buildMarkdown(manifest) {
  const lines = [
    `# Delivery & Artifact Handoff Report`,
    '',
    `- **Workspace**: \`${manifest.workspaceName}\``,
    `- **Task Filter**: \`${manifest.taskId || 'all'}\``,
    `- **Generated At**: ${manifest.generatedAt}`,
    `- **Ready for Delivery (Classification Only)**: ${manifest.readyForDelivery ? 'Yes' : 'Needs Review'}`,
    `- **Deliverables**: ${manifest.counts.deliverables} (${fmtBytes(manifest.bytes.deliverables)})`,
    `- **Protected Sources**: ${manifest.counts.protected} (${fmtBytes(manifest.bytes.protected)})`,
    `- **Needs Review**: ${manifest.counts.review} (${fmtBytes(manifest.bytes.review)})`,
    `- **Disposable Candidates**: ${manifest.counts.disposable} (${fmtBytes(manifest.bytes.disposable)})`,
    `- **Quarantined Items**: ${manifest.counts.quarantined} (${fmtBytes(manifest.bytes.quarantined)})`,
    '',
    '> **Honest Boundary**: `readyForDelivery` indicates classification completeness in OutputLedger only; it does not substitute for functional testing, visual QA, or commercial sign-off.',
    '',
    '## Deliverables (Protected)',
    '',
  ]
  if (!manifest.deliverables.length) {
    lines.push('_No deliverables recorded for this scope yet._', '')
  } else {
    lines.push('| Path | Size | Reason | SHA-256 (12) | Task |', '| --- | ---: | --- | --- | --- |')
    for (const d of manifest.deliverables) {
      lines.push(`| \`${d.path}\` | ${fmtBytes(d.sizeBytes)} | ${d.reason.replaceAll('|', '\\|')} | \`${(d.fingerprint || '').slice(0, 12)}\` | ${d.taskId} |`)
    }
    lines.push('')
  }
  lines.push('## Needs Review', '')
  if (!manifest.review.length) {
    lines.push('_None._', '')
  } else {
    lines.push('| Path | Size | Reason |', '| --- | ---: | --- |')
    for (const r of manifest.review) {
      lines.push(`| \`${r.path}\` | ${fmtBytes(r.sizeBytes)} | ${r.reason.replaceAll('|', '\\|')} |`)
    }
    lines.push('')
  }
  lines.push('## Quarantine Batches', '')
  if (!manifest.batches.length) {
    lines.push('_No quarantine batches recorded._', '')
  } else {
    lines.push('| Batch ID | Status | Items | Size | Created |', '| --- | --- | ---: | ---: | --- |')
    for (const b of manifest.batches) {
      lines.push(`| \`${b.batchId}\` | ${b.status} | ${b.itemCount} | ${fmtBytes(b.totalBytes)} | ${b.createdAt} |`)
    }
    lines.push('')
  }
  lines.push(`---`, `*Generated locally by AgentOS Local v0.4.0 · Manifest Digest: \`${manifest.manifestDigest.slice(0, 16)}\`*`)
  return `${lines.join('\n')}\n`
}

function buildHtml(manifest) {
  const rows = (list) => list.length
    ? list.map((d) => `<tr><td><code>${escapeHtml(d.path)}</code></td><td>${escapeHtml(d.kind)}</td><td>${fmtBytes(d.sizeBytes)}</td><td>${escapeHtml(d.reason)}</td><td><code>${escapeHtml((d.fingerprint || '').slice(0, 12))}</code></td></tr>`).join('')
    : '<tr><td colspan="5" style="color:#64748b">None recorded</td></tr>'
  return `<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8"/>
<title>AgentOS Delivery Handoff — ${escapeHtml(manifest.workspaceName)}</title>
<style>
  body{font-family:system-ui,-apple-system,Segoe UI,sans-serif;max-width:960px;margin:32px auto;padding:0 20px;color:#0f172a;background:#f8fafc;line-height:1.5}
  .card{background:#fff;border:1px solid #e2e8f0;border-radius:12px;padding:24px;margin-bottom:20px;box-shadow:0 1px 2px rgba(0,0,0,.04)}
  h1{margin:0 0 8px;font-size:24px} h2{margin:0 0 12px;font-size:17px}
  .meta{color:#475569;font-size:13px;display:flex;flex-wrap:wrap;gap:14px}
  .kpis{display:grid;grid-template-columns:repeat(auto-fit,minmax(140px,1fr));gap:12px;margin:16px 0}
  .kpi{background:#f1f5f9;border-radius:8px;padding:12px}
  .kpi .v{font-size:20px;font-weight:700} .kpi .l{font-size:12px;color:#475569}
  table{width:100%;border-collapse:collapse;font-size:13px}
  th,td{text-align:left;padding:8px 10px;border-bottom:1px solid #e2e8f0;vertical-align:top}
  th{background:#f8fafc;color:#475569;font-weight:600}
  code{background:#f1f5f9;padding:2px 5px;border-radius:4px;font-size:12px}
  .note{background:#eff6ff;border-left:4px solid #3b82f6;padding:12px 14px;font-size:13px;border-radius:6px}
</style>
</head>
<body>
  <div class="card">
    <h1>Delivery &amp; Artifact Handoff Report</h1>
    <div class="meta">
      <span>Workspace: <strong>${escapeHtml(manifest.workspaceName)}</strong></span>
      <span>Task: <code>${escapeHtml(manifest.taskId || 'all')}</code></span>
      <span>Generated: ${escapeHtml(manifest.generatedAt)}</span>
      <span>Digest: <code>${escapeHtml(manifest.manifestDigest.slice(0, 16))}</code></span>
    </div>
    <div class="kpis">
      <div class="kpi"><div class="v">${manifest.counts.deliverables}</div><div class="l">Deliverables (${fmtBytes(manifest.bytes.deliverables)})</div></div>
      <div class="kpi"><div class="v">${manifest.counts.protected}</div><div class="l">Protected (${fmtBytes(manifest.bytes.protected)})</div></div>
      <div class="kpi"><div class="v">${manifest.counts.review}</div><div class="l">Needs Review</div></div>
      <div class="kpi"><div class="v">${manifest.counts.disposable}</div><div class="l">Disposable (${fmtBytes(manifest.bytes.disposable)})</div></div>
      <div class="kpi"><div class="v">${manifest.counts.quarantined}</div><div class="l">Quarantined (${fmtBytes(manifest.bytes.quarantined)})</div></div>
    </div>
    <div class="note">Classification completeness only (<code>readyForDelivery=${manifest.readyForDelivery}</code>). This certificate reflects OutputLedger records and SHA-256 fingerprints at generation time; it does not replace functional testing or visual QA.</div>
  </div>
  <div class="card"><h2>Deliverables (Protected)</h2><table><thead><tr><th>Path</th><th>Kind</th><th>Size</th><th>Reason</th><th>SHA-256</th></tr></thead><tbody>${rows(manifest.deliverables)}</tbody></table></div>
  <div class="card"><h2>Needs Review</h2><table><thead><tr><th>Path</th><th>Kind</th><th>Size</th><th>Reason</th><th>SHA-256</th></tr></thead><tbody>${rows(manifest.review)}</tbody></table></div>
  <div class="card"><h2>Disposable Candidates</h2><table><thead><tr><th>Path</th><th>Kind</th><th>Size</th><th>Reason</th><th>SHA-256</th></tr></thead><tbody>${rows(manifest.disposable)}</tbody></table></div>
</body>
</html>`
}

export async function outputHandoffReport(args = {}) {
  const format = String(args.format || 'json').toLowerCase()
  if (!['json', 'markdown', 'html'].includes(format)) {
    throw new Error('format must be json, markdown, or html')
  }
  const lic = await getLicenseStatus()
  if (format === 'html' && (!lic.valid || !lic.features.handoffExport)) {
    throw new Error('Branded HTML Delivery Handoff Reports require AgentOS Local Pro (JSON and Markdown remain free). Upgrade at https://tialla.org/agentos/#pricing')
  }
  const taskId = args.taskId ? safeId(args.taskId) : null
  const registry = (await readJson(REGISTRY_FILE, null)) || { artifacts: [] }
  const artifacts = (registry.artifacts || []).filter((a) => !taskId || a.taskId === taskId)
  const batches = (await readBatchDetails(DATA_DIR)).map((b) => ({
    batchId: b.batchId,
    status: b.status,
    createdAt: b.createdAt,
    itemCount: b.items?.length || 0,
    totalBytes: (b.items || []).reduce((s, i) => s + (i.sizeBytes || 0), 0),
  }))

  const mapItem = (a) => ({
    outputId: a.id,
    path: a.path,
    taskId: a.taskId,
    kind: a.kind,
    disposition: a.disposition,
    status: a.status,
    reason: a.reason,
    createdBy: a.createdBy,
    parents: a.parents || [],
    tags: a.tags || [],
    sizeBytes: a.current?.sizeBytes || 0,
    fingerprint: a.current?.fingerprint || null,
    updatedAt: a.updatedAt,
  })

  const deliverables = artifacts.filter((a) => a.status === 'active' && a.kind === 'deliverable').map(mapItem)
  const protectedItems = artifacts.filter((a) => a.status === 'active' && a.disposition === 'protected').map(mapItem)
  const review = artifacts.filter((a) => a.status === 'active' && a.disposition === 'review').map(mapItem)
  const disposable = artifacts.filter((a) => a.status === 'active' && a.disposition === 'disposable').map(mapItem)
  const quarantined = artifacts.filter((a) => a.status === 'quarantined').map(mapItem)
  const sumBytes = (list) => list.reduce((s, x) => s + (x.sizeBytes || 0), 0)

  const body = {
    schema: 'agentos.handoff.v1',
    generatedAt: now(),
    workspaceName: path.basename(WORKSPACE_ROOT) || WORKSPACE_ROOT,
    taskId,
    readyForDelivery: deliverables.length > 0 && review.length === 0,
    counts: {
      total: artifacts.length,
      deliverables: deliverables.length,
      protected: protectedItems.length,
      review: review.length,
      disposable: disposable.length,
      quarantined: quarantined.length,
    },
    bytes: {
      deliverables: sumBytes(deliverables),
      protected: sumBytes(protectedItems),
      review: sumBytes(review),
      disposable: sumBytes(disposable),
      quarantined: sumBytes(quarantined),
    },
    deliverables,
    protectedItems,
    review,
    disposable,
    quarantined,
    batches,
  }
  const manifestDigest = hashText(JSON.stringify(body))
  const manifest = { ...body, manifestDigest }

  const ext = format === 'markdown' ? '.md' : `.${format}`
  const defaultOut = path.join(HANDOFF_DIR, `handoff-${taskId || 'all'}-${manifestDigest.slice(0, 10)}${ext}`)
  const outFile = args.reportPath ? resolveWorkspace(args.reportPath) : defaultOut
  await fs.mkdir(path.dirname(outFile), { recursive: true })
  let rendered = ''
  if (format === 'json') {
    await writeJsonAtomic(outFile, manifest)
  } else if (format === 'markdown') {
    rendered = buildMarkdown(manifest)
    await fs.writeFile(outFile, rendered, 'utf8')
  } else {
    rendered = buildHtml(manifest)
    await fs.writeFile(outFile, rendered, 'utf8')
  }

  return {
    saved: true,
    format,
    reportPath: relativeWorkspace(outFile),
    manifestDigest,
    readyForDelivery: manifest.readyForDelivery,
    counts: manifest.counts,
    bytes: manifest.bytes,
    preview: format === 'markdown' ? rendered.slice(0, 2000) : undefined,
    note: 'Handoff report reflects OutputLedger metadata and SHA-256 fingerprints at generation time; it does not replace functional or visual QA.',
  }
}
