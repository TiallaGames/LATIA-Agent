import fs from 'node:fs/promises'
import path from 'node:path'
import {
  DATA_DIR, boundedInteger, estimateTokens, hashText, now, readJson, relativeWorkspace,
  requiredString, safeId, writeJsonAtomic,
} from './lib.js'

const EVIDENCE_DIR = path.join(DATA_DIR, 'evidence')
const INDEX_FILE = path.join(EVIDENCE_DIR, 'index.json')
const CONTENT_DIR = path.join(EVIDENCE_DIR, 'content')
const KINDS = ['official', 'vendor', 'community', 'unverified', 'file']

function normalizeContent(input) {
  let text = requiredString(input, '材料内容', 250000).replaceAll('\r\n', '\n')
  if (/<html|<body|<script|<div|<p[\s>]/i.test(text)) {
    text = text
      .replace(/<script\b[^>]*>[\s\S]*?<\/script>/gi, ' ')
      .replace(/<style\b[^>]*>[\s\S]*?<\/style>/gi, ' ')
      .replace(/<[^>]+>/g, ' ')
      .replaceAll('&nbsp;', ' ')
      .replaceAll('&amp;', '&')
      .replaceAll('&lt;', '<')
      .replaceAll('&gt;', '>')
      .replaceAll('&quot;', '"')
      .replaceAll('&#39;', "'")
    return text.replace(/[ \t]+/g, ' ').replace(/\n{3,}/g, '\n\n').trim()
  }
  return text.trim()
}

function chunkContent(text) {
  const chunks = []
  let start = 0
  while (start < text.length && chunks.length < 600) {
    const maximumEnd = Math.min(start + 440, text.length)
    let end = maximumEnd
    if (maximumEnd < text.length) {
      const paragraph = text.lastIndexOf('\n\n', maximumEnd)
      const newline = text.lastIndexOf('\n', maximumEnd)
      if (paragraph >= start + 220) end = paragraph + 2
      else if (newline >= start + 220) end = newline + 1
    }
    const chunk = text.slice(start, end)
    if (chunk.trim()) chunks.push({ index: chunks.length, text: chunk })
    start = end
  }
  return chunks
}

function queryTerms(query) {
  const lower = query.toLowerCase()
  const english = lower.match(/[a-z0-9][a-z0-9.+_/-]{1,}/g) || []
  const chinese = lower.match(/[\u3400-\u9fff]{2,}/g) || []
  const bigrams = chinese.flatMap((sequence) => {
    if (sequence.length === 2) return [sequence]
    const terms = []
    for (let index = 0; index < sequence.length - 1; index += 1) terms.push(sequence.slice(index, index + 2))
    return terms
  })
  const stop = new Set(['什么', '如何', '为什么', '可以', '我们', '需要', '进行', '这个', '一个', '是否', '以及', '因为', '所以'])
  return [...new Set([...english, ...bigrams])].filter((term) => !stop.has(term)).slice(0, 50)
}

function scoreChunk(record, chunk, terms) {
  const text = chunk.text.toLowerCase()
  const title = record.title.toLowerCase()
  const note = record.note.toLowerCase()
  let score = 0
  for (const term of terms) {
    if (title.includes(term)) score += 5
    if (note.includes(term)) score += 2
    if (text.includes(term)) score += Math.min(4, text.split(term).length - 1)
  }
  if (record.kind === 'official' && score > 0) score += 0.5
  return score
}

export async function evidenceIngest(args) {
  const topic = requiredString(args.topic, '研究主题', 500)
  const source = requiredString(args.source, '来源', 2000)
  const title = requiredString(args.title, '来源标题', 1000)
  const kind = args.kind || 'file'
  if (!KINDS.includes(kind)) throw new Error(`证据类型必须是：${KINDS.join(', ')}`)
  const content = normalizeContent(args.content)
  const note = typeof args.note === 'string' ? args.note.trim().slice(0, 3000) : ''
  const chunks = chunkContent(content)
  if (!chunks.length) throw new Error('材料没有可索引的文本')
  const contentHash = hashText(content)
  const id = safeId(`SRC-${hashText(`${topic}|${source}|${contentHash}`).slice(0, 16)}`)
  const timestamp = now()
  const contentFile = path.join(CONTENT_DIR, `${contentHash}.txt`)
  await fs.mkdir(CONTENT_DIR, { recursive: true })
  try {
    await fs.access(contentFile)
  } catch {
    await fs.writeFile(contentFile, `${content}\n`, 'utf8')
  }
  const index = await readJson(INDEX_FILE, [])
  const previous = index.find((item) => item.id === id)
  const record = {
    schema: 'evidencepack.v1', id, topic, source, title, kind, note, contentHash,
    contentFile: relativeWorkspace(contentFile), chunks,
    createdAt: previous?.createdAt || timestamp, updatedAt: timestamp,
  }
  const next = [...index.filter((item) => item.id !== id), record]
  await writeJsonAtomic(INDEX_FILE, next)
  return {
    saved: true, id, contentHash, chunkCount: chunks.length,
    estimatedSourceTokens: estimateTokens(content), contentFile: record.contentFile,
    message: '全文已保存在工作区；后续用 evidence_pack 按问题取回相关片段。',
  }
}

export async function evidencePack(args) {
  const query = requiredString(args.query, '查询问题', 3000)
  const tokenBudget = boundedInteger(args.tokenBudget, 1600, 256, 12000)
  const maxItems = boundedInteger(args.maxItems, 6, 1, 20)
  const index = await readJson(INDEX_FILE, [])
  const kinds = args.kinds || []
  if (!Array.isArray(kinds) || kinds.some((kind) => !KINDS.includes(kind))) throw new Error('kinds 包含不支持的证据类型')
  const records = index.filter((record) => (!args.topic || record.topic === args.topic) && (!kinds.length || kinds.includes(record.kind)))
  const terms = queryTerms(query)
  const candidates = records.flatMap((record) => record.chunks.map((chunk) => ({
    record, chunk, score: scoreChunk(record, chunk, terms),
  }))).filter((item) => item.score > 0)
    .sort((a, b) => b.score - a.score || b.record.updatedAt.localeCompare(a.record.updatedAt))
  const fragments = []
  const lines = [`# EvidencePack`, `查询：${query}`, '']
  let omitted = 0
  for (const candidate of candidates.slice(0, maxItems)) {
    const { record, chunk, score } = candidate
    const section = [
      `## ${record.id} / 片段 ${chunk.index + 1} / 相关度 ${score.toFixed(1)}`,
      `来源：${record.title} — ${record.source}`,
      `类型：${record.kind} · 内容哈希：${record.contentHash.slice(0, 12)}`,
      chunk.text,
      record.note ? `使用边界：${record.note}` : '',
      '',
    ].filter(Boolean)
    if (estimateTokens([...lines, ...section].join('\n')) > tokenBudget) {
      omitted += 1
      continue
    }
    lines.push(...section)
    fragments.push({
      evidenceId: record.id, chunkIndex: chunk.index, source: record.source,
      title: record.title, kind: record.kind, quote: chunk.text, note: record.note,
      contentHash: record.contentHash, score: Number(score.toFixed(2)),
    })
  }
  return {
    query,
    matchedChunks: candidates.length,
    returnedChunks: fragments.length,
    omittedByBudget: omitted + Math.max(0, candidates.length - maxItems),
    estimatedTokens: estimateTokens(lines.join('\n')),
    tokenBudget,
    fragments,
    markdown: lines.join('\n').trim(),
    message: candidates.length ? '仅返回已入库且与查询匹配的原文片段。' : '没有匹配片段；请调整查询或先导入材料。',
  }
}

export async function evidenceList(args) {
  const index = await readJson(INDEX_FILE, [])
  return {
    sources: index.filter((record) => !args.topic || record.topic === args.topic).map((record) => ({
      id: record.id, topic: record.topic, source: record.source, title: record.title,
      kind: record.kind, note: record.note, contentHash: record.contentHash,
      chunkCount: record.chunks.length, updatedAt: record.updatedAt,
    })),
  }
}
